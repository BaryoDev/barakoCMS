// Walks the whole story in a sandboxed frame under the page host's content policy, and fails on any
// console error, any sideways page scroll, or an answer that is not the expected one.
// Usage: node walk.cjs <site folder> <screenshot folder> [--cors] [--blanks <folder>] [--widths 360,1280]
// --blanks is a folder with the official sf5.xlsx, sf6.xlsx, sf8.xlsx and sf10-jhs.xlsx. They are never part of the repository or
// the site, so without it the walk says that filling them was not tried.
// --cors lets the frame fetch its own files, which some hosts allow and some do not.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const { compare, words } = require('./xlsx-cells.cjs');

const [site, shots] = process.argv.slice(2);
const cors = process.argv.includes('--cors');
const blanks = process.argv.includes('--blanks') ? process.argv[process.argv.indexOf('--blanks') + 1] : null;
const widths = process.argv.includes('--widths') ? process.argv[process.argv.indexOf('--widths') + 1].split(',').map(Number) : [360, 390, 720, 1280];
const CSP = "default-src 'none'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src https://fonts.gstatic.com data:; img-src data: blob: 'self'; connect-src 'self'; worker-src blob: 'self'";
const TYPES = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.wasm': 'application/wasm', '.webp': 'image/webp' };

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

// Made-up kilos and metres. The last column of BMI is worked out here again, apart from the page.
const SF8_BOYS = [['999900000001', 'Bakya, Andoy Tabo', '03/14/2015', 12, 38.5, 1.46], ['999900000002', 'Kutsara, Benjo Mangkok', '11/02/2014', 12, 41, 1.5],
  ['999900000003', 'Parol, Carlito Kandila', '01/27/2015', 12, 36.2, 1.44], ['999900000004', 'Salakot, Dindo Kapote', '09/09/2014', 12, 44.8, 1.53],
  ['999900000005', 'Walis, Edong Pandakot', '05/21/2015', 12, 39.7, 1.48]];
const SF8_GIRLS = [['999900000006', 'Banig, Luningning Unan', '02/08/2015', 12, 37.4, 1.45], ['999900000011', 'Duyan, Ligaya Kumot', '07/12/2015'],
  ['999900000007', 'Kaldero, Mayumi Sandok', '12/19/2014', 12, 42.6, 1.52], ['999900000008', 'Payong, Nenita Bota', '04/03/2015', 12, 40.1, 1.49],
  ['', 'Suklay, Perlita Salamin', '10/30/2014', 12, 43.3, 1.51], ['999900000010', 'Tsinelas, Rosing Medyas', '06/01/2015', 12, 36.9, 1.43]];
const health = (first, rows) => rows.flatMap(([lrn, name, born, age, kilos, metres], i) => Object.entries({
  B: lrn, C: name, G: born, H: age, I: kilos, J: metres, K: metres && Number((metres * metres).toFixed(4)), L: metres && Number((kilos / (metres * metres)).toFixed(2)),
}).filter(([, value]) => value).map(([column, value]) => [column + (first + i), String(value)]));
const SF8 = {
  E5: 'Kunwari Academy', F7: '7', H7: 'Sampaguita', O7: '2027-2028', A119: '06/14/2027',
  ...Object.fromEntries([...health(12, SF8_BOYS), ...health(65, SF8_GIRLS)]),
};
// The rows of SF5 in the order of the class list.
const ROWS = { 'Bakya, Andoy T.': 13, 'Kutsara, Benjo M.': 14, 'Parol, Carlito K.': 15, 'Salakot, Dindo K.': 16, 'Walis, Edong P.': 17,
  'Banig, Luningning U.': 34, 'Duyan, Ligaya K.': 35, 'Kaldero, Mayumi S.': 36, 'Payong, Nenita B.': 37, 'Suklay, Perlita S.': 38, 'Tsinelas, Rosing M.': 39 };
const FOR_SUMMER = ['Parol, Carlito K.', 'Walis, Edong P.'];

const map = name => JSON.parse(fs.readFileSync(path.join(__dirname, '../../../forms/maps', name + '.json'), 'utf8'));
// The map says which cells of the official file are cleared. Nothing else may be emptied.
function assertOnlyLeftovers(emptied, code) {
  const column = letters => [...letters].reduce((n, c) => n * 26 + c.charCodeAt(0) - 64, 0);
  const [cell, ranges] = [/([A-Z]+)(\d+)/, (map(code).clear ?? []).map(c => c.range.split(':'))];
  const inside = at => ranges.some(([from, to = from]) => {
    const [[, c, r], [, c1, r1], [, c2, r2]] = [at, from, to].map(a => cell.exec(a));
    return column(c) >= column(c1) && column(c) <= column(c2) && +r >= +r1 && +r <= +r2;
  });
  assert.equal(emptied.length > 0, ranges.length > 0, code);
  for (const place of emptied) assert.ok(inside(place.split(' ')[1]), place + ' was emptied');
}

// The pictures of the staff screens. None is asked for before the part is opened, and each is the one for this width.
// The longer list closes again after a choice, and the button to run the check has the focus.
async function plant(on, name) {
  const choice = on('#plant-' + name);
  const isInMore = !await choice.isVisible();
  if (isInMore) await on('#more-mistakes').click();
  await choice.click();
  assert.equal(await choice.getAttribute('aria-pressed'), 'true');
  if (!isInMore) return;
  assert.equal(await choice.isVisible(), false);
  assert.equal(await on('#run-check').evaluate(b => b === document.activeElement), true);
}

// Three parts, in the order the staff screen has them, and each one about something the page names.
async function severalAtOnce(on, shot) {
  await on('#plant-several').click();
  await on('#run-check').click();
  assert.equal(await on('#findings').textContent(), '4 findings');
  assert.deepEqual(await on('[data-severity] > h4').allTextContents(), ['Do these first', 'Then look at these', 'Good to know']);
  assert.deepEqual(await on('[data-severity=Error] h5, [data-severity=Warning] h5').allTextContents(),
    ['Billed twice, or mixed up with another child (1)', 'Who is on the bill (1)', 'Amounts billed, and what is on the account (1)', 'Numbers, papers and dates (1)']);
  assert.match(await on('#bill tfoot').textContent(), /63,500\.00/);
  assert.deepEqual(await on('#bill tbody th small').allTextContents(), [1, 3, 5, 6, 8, 10, 11, 7].map(n => `Line ${n}`));
  await shot('vouchers-several');
}

async function moneyAndChildren(on, shot) {
  await plant(on, 'paid-in-parts');
  assert.match(await on('#bill caption').textContent(), /^The bill sent on 10 September 2027$/);
  assert.match(await on('#bill tfoot').textContent(), /56,000\.00/);
  assert.equal(await on('#bill-received').textContent(), '28,000.00');
  await on('#run-check').click();
  await shot('vouchers-in-parts');
  await plant(on, 'same-child');
  assert.equal(await on('#bill-received').count(), 0);
  await on('#run-check').click();
  await shot('vouchers-same-child');
  await on('#two-children').click();
  assert.equal(await on('#plant-two-children').getAttribute('aria-pressed'), 'true');
  assert.equal(await on('#findings').textContent(), 'No mistakes found');
  assert.equal(await on('[data-code="VCH-MAYBE-SAME-CHILD"]').count(), 0);
  assert.ok(await on('.finding.Info').count() > 0);
}

async function realSystem(on, frame, shot, tab, width, asked) {
  assert.deepEqual(asked, []);
  await tab('real');
  const pictures = on('.pictures img');
  const names = fs.readdirSync(path.join(site, 'pictures')).filter(f => f.endsWith(width >= 900 ? '-wide.webp' : '-phone.webp'));
  assert.equal(names.length, 11);
  assert.equal(await pictures.count(), names.length);
  for (let i = 0; i < names.length; i++) {
    await pictures.nth(i).scrollIntoViewIfNeeded();
    const [wide, tall] = await pictures.nth(i).evaluate(async img => { await img.decode(); return [img.naturalWidth, img.naturalHeight]; });
    assert.deepEqual([wide, tall], [width >= 900 ? 2200 : 780, 1576]);
    assert.match(await pictures.nth(i).getAttribute('alt'), /\w.*\. Made-up learners\.$/);
  }
  assert.deepEqual([...asked].sort(), names.sort());
  await shot('real');
  const commands = await on('.run code').allTextContents();
  assert.equal(commands.length, 9);
  assert.ok(commands.some(c => c.endsWith('backup')) && commands.some(c => c.includes(' restore ')));
  assert.match(await on('#run').textContent(), /More computers in one office/);
  for (const [i, command] of commands.entries()) {
    await on('#copy-run-' + i).click();
    await on('#copy-run-' + i, { hasText: /^Copied$/ }).waitFor();
    assert.equal(await frame.evaluate(() => window.copied), command);
  }
}

async function officialBlanks(page, on, frame, shot, tab, averages, own) {
  const asked = [];
  page.on('request', r => asked.push(r.url()));
  const pick = (name, buffer) => on('#blank').setInputFiles({ name, mimeType: 'application/octet-stream', buffer });
  const refused = async (name, buffer, words) => {
    await pick(name, buffer);
    await on('#blank-problem', { hasText: words }).waitFor();
    assert.equal(await on('#filled').count(), 0);
    assert.match(await on('#blank-problem').textContent(), /https:\/\/support\.lis\.deped\.gov\.ph\/support\/$/);
  };
  const fill = async (name, expected, lostNames, note) => {
    const blank = fs.readFileSync(path.join(blanks, name));
    await pick(name, blank);
    await on('#filled', { hasText: name.split(/[.-]/)[0].toUpperCase() + ' is filled in' }).waitFor({ timeout: 30000 });
    if (name.startsWith('sf10')) await on('#blank-learner').selectOption('learner-2');
    await on('#save-form-0').click();
    await on('#save-form-0', { hasText: 'Saved' }).waitFor();
    const copy = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
    fs.writeFileSync(own('filled-' + name), copy);
    const result = compare(blank, copy);
    assert.ok(result.compared > 500, `only ${result.compared} cells compared`);
    assert.deepEqual(result.changed, expected);
    assert.deepEqual(result.other, []);
    assertOnlyLeftovers(result.emptied, name.replace('.xlsx', ''));
    assert.equal(result.recalculated > 0, name === 'sf8.xlsx');
    assert.equal(/left over in DepEd/.test(await on('.filled-count').textContent()), result.emptied.length > 0);
    assert.deepEqual(result.lostNames, lostNames);
    const seen = await on('#official .paper.tall td.line').allTextContents();
    assert.deepEqual([...seen].sort(), Object.values(expected).sort());
    assert.match(await on('.filled-count').textContent(), new RegExp(`^${seen.length} boxes filled in`));
    // A filled box ends where its text ends, so the empty boxes beside it do not look filled.
    if (name === 'sf6.xlsx' && expected.E11) assert.equal(await on('#official .paper.tall td.line', { hasText: /^9$/ }).first().getAttribute('colspan'), null);
    if (note) assert.match(await on('#filled-notes').textContent(), note);
    // The page says either what else was changed or that nothing was.
    assert.equal(/Nothing else was changed/.test(await on('.filled-count').textContent()), await on('.filled-changed').count() === 0);
    await on('#filled').scrollIntoViewIfNeeded();
    await shot('blank-' + name.replace('.xlsx', ''));
    return copy;
  };

  assert.equal(await on('#address').textContent(), 'https://support.lis.deped.gov.ph/support/');
  assert.match(await on('#stays').textContent(), /stays in your browser/);
  assert.match(await on('#stays-empty').textContent(), /grading order of 2015.*four quarters.*have not seen an official blank for three terms/);
  assert.match(await on('#other-maps').textContent(), /do not fit a Grade 7 class/);
  await refused('notes.xlsx', Buffer.from('not a workbook'), 'not the original file from DepEd');
  await refused('big.xlsx', Buffer.alloc(10 * 1024 * 1024 + 1), 'larger than 10 MB');
  await refused('other.xlsx', fs.readFileSync(own('school-SF1.xlsx')), 'not the original file from DepEd');
  await shot('blank-refused');
  if (blanks) {
    const narrow = /"Sampaguita" is there in full, but the box is narrow/;
    const names = { sf5: ['docProps/app.xml', 'docProps/core.xml', 'xl/comments1.xml', 'xl/workbook.xml'], sf6: ['docProps/app.xml', 'docProps/core.xml', 'xl/workbook.xml'], sf8: ['docProps/app.xml', 'docProps/core.xml', 'xl/sharedStrings.xml', 'xl/workbook.xml'], sf10: ['docProps/app.xml', 'docProps/core.xml', 'xl/sharedStrings.xml', 'xl/workbook.xml'] };
    const sf5 = await fill('sf5.xlsx', SF5, names.sf5, narrow);
    assert.match(await on('#filled-notes').textContent(), /Suklay, Perlita S\. has no LRN yet/);
    assert.match(await on('#filled-notes').textContent(), /11 of 11 learners have no final grades yet/);
    await refused('sf5-again.xlsx', sf5, 'not the original file from DepEd');
    if (fs.existsSync(path.join(blanks, 'sf10-es.xlsx'))) await refused('sf10-es.xlsx', fs.readFileSync(path.join(blanks, 'sf10-es.xlsx')), 'This page knows four files');
    await fill('sf6.xlsx', { D7: 'Kunwari Academy', V7: '2027-2028' }, names.sf6, /11 of 11 learners have no final grades yet/);
    const sf8 = await fill('sf8.xlsx', SF8, names.sf8, /made up.*Duyan, Ligaya K\. has no height and weight yet/);
    await refused('sf8-again.xlsx', sf8, 'not the original file from DepEd');
    await fill('sf10-jhs.xlsx', SF10, names.sf10, narrow);

    // With the year graded, SF5 takes the averages the report cards show, and SF6 counts them.
    await tab('report-card');
    await on('#fill-year').click();
    await tab('forms');
    const graded = Object.entries(averages).flatMap(([name, average]) => [['F' + ROWS[name], average], ...(FOR_SUMMER.includes(name) ? [] : [['G' + ROWS[name], 'PROMOTED']])]);
    assert.equal(graded.length, 20);
    await fill('sf5.xlsx', { ...SF5, ...Object.fromEntries(graded), M15: '3', N15: '6', O15: '9', M19: '0', N19: '0', O19: '0' }, names.sf5,
      /Parol, Carlito K\.: For the Summer Remedial Class: Mathematics\. The form prints no word for this/);
    await fill('sf6.xlsx', {
      D7: 'Kunwari Academy', V7: '2027-2028', C11: '3', D11: '6', E11: '9', U11: '3', V11: '6', W11: '9', C13: '0', D13: '0', E13: '0', U13: '0', V13: '0', W13: '0',
    }, names.sf6, /is in no count/);
    await on('#undo').click();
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

async function reportCard(on, frame, shot, own) {
  const line = async area => (await on('#card tr', { hasText: area }).first().locator('td').allTextContents()).map(t => t.trim());
  assert.match(await on('#card').textContent(), /school layout, not the official SF9/);
  assert.match(await on('.top').textContent(), /School layout, not the official SF9/);
  assert.match(await on('#never-held').textContent(), /never holds back/);
  await on('#card-learner').selectOption('learner-6');
  assert.deepEqual((await line('Mathematics')).slice(0, 5), ['Mathematics', '86', '', '', '']);
  assert.match(await on('#card').textContent(), /Filipino, Term 1: no grade yet/);
  await shot('report-card-term-1');
  // With grades missing, the end of the year stays blank and says why, on a second page when the notes are long.
  await on('#through').selectOption('3');
  assert.match(await on('#results').textContent(), /General average and promotion: not worked out yet, because there is no final grade for Filipino/);
  assert.deepEqual((await line('General average')).slice(1).filter(Boolean), []);
  assert.equal(await on('#card-2').count(), 1);
  assert.equal(await on('#staff-notes').count(), 0);
  assert.match(await on('#awards').textContent(), /Nobody can be named yet.*Not decided yet\. There is no general average yet\.Bakya, Andoy T\.; Banig/);
  await shot('report-card-waiting');
  await on('#fill-year').click();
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
  fs.writeFileSync(own('report-card.xlsx'), file);
  // What another answer would change is for the school. It is not on the card and not in the file.
  assert.equal(await on('#card-2').count(), 0);
  assert.match(await on('#staff-notes').textContent(), /never on the card.*The general average 87 would be 86 with this answer: an exact half goes down\./);
  assert.doesNotMatch(await on('#staff-notes').textContent(), /\([a-z]+\.\w+\)|SummerRemedialClass/);
  assert.match(words(file), /Banig, Luningning Unan/);
  assert.doesNotMatch(words(file) + await on('#card').textContent(), /would be|with this answer|not confirmed/);
  assert.match(await on('#awards').textContent(), /Nobody can be named yet.*derogatory record this year\./);
  await on('#no-records').check();
  assert.equal(await on('#awardees').textContent(), 'Qualified, in alphabetical order: Bakya, Andoy T.; Kaldero, Mayumi S.; Tsinelas, Rosing M.');
  assert.equal(await on('.not-decided').count(), 0);
  await shot('awards');
  const averages = {};
  for (const option of await on('#card-learner option').all()) {
    await on('#card-learner').selectOption(await option.getAttribute('value'));
    averages[await option.textContent()] = /General average: (\d\d)/.exec(await on('#results').textContent())[1];
  }
  assert.equal(Object.keys(averages).length, 11);
  await on('#card-learner').selectOption('learner-5');
  assert.match(await on('#results').textContent(), /Summer Remedial Class: Mathematics, Science/);
  await on('#card-learner').selectOption('learner-6');
  return averages;
}

// What the class needs to have in each form, and a word of what stays empty.
const SCHOOL_FORMS = {
  SF1: { sheets: 1, has: /Bakya, Andoy Tabo.*Tsinelas, Rosing Medyas/s, empty: /Address, parents, guardian and contact number/ },
  SF2: { sheets: 1, has: /Month: July 2027.*School days: 11.*I certify that this report is true and correct/s, empty: /Half boxes for late learners/ },
  SF3: { sheets: 1, has: /Mathematics 7 \(made up\)/, empty: /No book is back yet/ },
  SF4: { sheets: 2, has: /Month: July 2027.*Sampaguita/s, empty: /The other sections and grade levels/ },
  SF7: { sheets: 2, has: /School personnel/, empty: /Fund source, appointment, degree, major and minor/ },
};
async function schoolForms(on, frame, shot, own) {
  assert.match(await on('#own-layout').textContent(), /school's own layout\. It is not the official form/);
  assert.deepEqual(await on('#school-form option').evaluateAll(all => all.map(o => o.value)), Object.keys(SCHOOL_FORMS));
  for (const [code, { sheets, has, empty }] of Object.entries(SCHOOL_FORMS)) {
    await on('#school-form').selectOption(code);
    assert.equal(await on('#school-layouts .paper').count(), sheets, code);
    assert.equal(await on('#school-layouts .error').count(), 0, code);
    assert.equal(await on('#sheet-month').count(), ['SF2', 'SF4'].includes(code) ? 1 : 0);
    const drawn = (await on('#school-layouts .paper').allTextContents()).join(' ');
    assert.match(drawn, has);
    assert.equal(drawn.split('own layout, not the official DepEd form').length - 1, sheets, code);
    assert.match(await on('#layout-notes').textContent(), empty);
    await on('#save-xlsx').click();
    await on('#save-xlsx', { hasText: 'Saved' }).waitFor();
    const file = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
    assert.equal(file.subarray(0, 2).toString(), 'PK');
    fs.writeFileSync(own(`school-${code}.xlsx`), file);
    assert.match(words(file), /own layout, not the official DepEd form/);
    await on('#school-layouts').scrollIntoViewIfNeeded();
    await shot('school-' + code.toLowerCase());
  }
  await on('#school-form').selectOption('SF2');
  assert.equal(await notEnrolled(on), 10);
}
// The learner who enrolled on 16 July has a mark of her own on each class day before it.
const notEnrolled = on => on('#paper td', { hasText: /^N$/ }).count();

async function lisCheck(on, shot) {
  assert.match(await on('#lis-upload').textContent(), /^For school year 2015-2016, DepEd let private schools upload this list\..*typing on screen\.Nobody has confirmed if upload still works\.Ask your division office\.$/);
  assert.equal(await on('#lis-count').textContent(), '11 learners: 33 errors and 1 warning, in 4 groups.');
  assert.deepEqual(await on('#lis .finding').evaluateAll(all => all.map(f => f.dataset.code)),
    ['LIS-MOTHERS-MAIDEN-NAME-MISSING', 'LIS-GUARDIAN-MISSING', 'LIS-GUARDIAN-RELATIONSHIP-MISSING', 'LIS-LRN-MISSING']);
  assert.match(await on('#lis .finding').first().textContent(), /All 11 learners\..*LIS Users Manual/);
  assert.match(await on('#lis .finding.Warning').textContent(), /10\. Suklay, Perlita S\./);
  await on('#lis').scrollIntoViewIfNeeded();
  await shot('lis');
}

// Ñ is its own letter after N, and a space comes before a letter.
async function sortedNames(on, tab) {
  const added = ['Nuzog', 'Nuñal', 'Dela Plorera', 'De la Plorera'];
  for (const lastName of added) {
    await tab('learners');
    await on('#lastName').fill(lastName);
    await on('#firstName').fill('Kunwari');
    await on('#birthDate').fill('2015-03-03');
    await on('#sex').selectOption('Female');
    await on('#enrol').click();
    await on('#family-owes').waitFor();
  }
  await tab('class-record');
  const names = (await on('#grid tbody th.name').allTextContents()).map(name => name.split(',')[0]).filter(name => added.includes(name));
  assert.deepEqual(names, ['De la Plorera', 'Dela Plorera', 'Nuñal', 'Nuzog']);
  // The same birth date under two spellings is one learner twice, or two people. A person has to look.
  await tab('forms');
  const twice = on('#lis .finding[data-code="LIS-MAYBE-SAME-PERSON"]');
  assert.equal(await twice.getAttribute('class'), 'finding Warning');
  assert.equal(await twice.locator('dd').first().locator('div').count(), 2);
  assert.match(await twice.textContent(), /De la Plorera, Kunwari.*Dela Plorera, Kunwari/);
}

async function story(browser, base, width, theme) {
  const context = await browser.newContext({ viewport: { width, height: width < 600 ? 800 : 860 }, hasTouch: width < 600 });
  await context.addCookies([{ name: 'theme', value: theme, url: base, sameSite: 'Lax' }]);
  const page = await context.newPage();
  await page.addInitScript(() => {
    const save = async ({ data }) => { window.savedFile = btoa(Array.from(data, byte => String.fromCharCode(byte)).join('')); return { status: 'saved' }; };
    addEventListener('copy', e => { window.copied = e.target.value; });
    window.claude = { use: async name => name === 'downloads' ? { save } : null };
  });
  const problems = [];
  page.setDefaultTimeout(20000);
  page.on('console', m => { if (['error', 'warning'].includes(m.type())) { problems.push(`${m.type()}: ${m.text()}`); console.error(m.text()); } });
  const pictures = [];
  page.on('request', q => { if (/\/pictures\//.test(q.url())) pictures.push(path.basename(q.url())); });
  page.on('pageerror', e => { problems.push('pageerror: ' + e.message); console.error(e.stack); });
  await page.goto(base + '/frame');
  const frame = page.frames().find(f => f.url().includes('/site/')) ?? await (await page.waitForSelector('iframe')).contentFrame();
  const on = (selector, options) => frame.locator(selector, options);
  const own = name => path.join(shots, `${width}-${theme}-${name}`);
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
  const averages = await reportCard(on, frame, shot, own);
  await on('#undo').click();
  await tab('forms');
  await schoolForms(on, frame, shot, own);
  await lisCheck(on, shot);
  assert.equal(await on('#forms-table tbody tr').count(), 10);
  await shot('forms');
  await officialBlanks(page, on, frame, shot, tab, averages, own);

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
    ['enrolled-twice', 'Warning', 'VCH-TWO-ENROLMENTS', /is enrolled twice at the same time/],
    ['impossible-attendance', 'Warning', 'VCH-ATTENDANCE-NOT-POSSIBLE', /numbers that cannot be true/],
    ['lrn-on-another', 'Warning', 'VCH-LRN-ON-ANOTHER-RECORD', /is also on another learner record/],
    ['certificate-on-another', 'Warning', 'VCH-CERTIFICATE-ON-ANOTHER-GRANT', /is also on the grant of another learner/],
    ['wrong-year', 'Error', 'VCH-SCHOOL-YEAR-DIFFERS', /does not fit the billing/],
    ['wrong-instalment', 'Warning', 'VCH-INSTALMENT-WRONG', /is billed for an instalment that does not exist/],
    ['impossible-amount', 'Warning', 'VCH-AMOUNT-NOT-POSSIBLE', /₱-8,000\.00, and the whole grant 3 is ₱8,000\.00/],
    ['impossible-charges', 'Warning', 'VCH-CHARGES-NOT-POSSIBLE', /has a total below zero/],
    ['not-marked-paid', 'Warning', 'VCH-NOT-MARKED-PAID', /₱8,000\.00 was received that no paid line accounts for/],
    ['paid-short', 'Warning', 'VCH-PAID-SHORT', /₱1,000\.00 is missing/],
    ['paid-too-much', 'Error', 'VCH-PAID-TOO-MUCH', /That is ₱1,000\.00 too much/],
    ['account-differs', 'Warning', 'VCH-PAYMENT-DIFFERS', /They are ₱800\.00 apart/],
    ['money-without-claim', 'Error', 'VCH-MONEY-WITHOUT-CLAIM', /^ESC paid for Kutsara, Benjo M\., who is not on its bill/],
    ['paper-waived', 'Warning', 'VCH-DOCUMENTS-MISSING', /a waived paper is not on file.*whether the school may waive it/],
    ['paper-after-bill', 'Warning', 'VCH-PAPER-AFTER-BILL', /The bill says 6 Sep 2027.*proof of income class on 20 Sep 2027/],
  ];
  const notes = [
    ['same-grade-last-year', 'VCH-INFO-LEFT-SAME-GRADE-LAST-YEAR', /^Parol, Carlito K\. was in the same grade for part of 2026-2027/],
    ['credit-not-posted', 'VCH-INFO-CREDIT-NOT-POSTED', /has no subsidy credit for it yet.*Parol, Carlito K/],
    ['no-summary', 'VCH-INFO-NO-SUMMARY', /^Bill 1 has no summary by grade for ESC/],
    ['grant-ended', 'VCH-GRANT-ENDED', /^Parol, Carlito K\. is on a draft bill and the grant has ended.*The billing cut-off is not known/],
    ['paid-in-parts', 'VCH-INFO-PART-PAID', /₱28,000\.00 of ₱56,000\.00 came in, and ₱28,000\.00 is still to come/],
    ['same-child', 'VCH-MAYBE-SAME-CHILD', /Are learners Bakya, Andoy T\. and Bakya, Andoi T\. the same child/],
  ];
  // Besides these: no mistake, several at once, and the two children who were compared.
  assert.equal(await on('.choices button').count(), planted.length + notes.length + 3);
  assert.equal(await on('#plant-paid-in-parts').isVisible(), false);
  await severalAtOnce(on, shot);
  for (const [name, severity, code, rule] of planted) {
    await plant(on, name);
    assert.equal(await on('#findings').count(), 0);
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), '1 finding', name);
    const finding = on('.finding.Error, .finding.Warning');
    assert.equal(await finding.count(), 1, name);
    assert.equal(await finding.getAttribute('data-code'), code);
    assert.ok((await finding.getAttribute('class')).includes(severity), name);
    const text = await finding.textContent();
    if (!['wrong-year', 'money-without-claim'].includes(name)) assert.match(text, /Parol, Carlito K\./);
    assert.match(text, rule);
    assert.doesNotMatch(text, /(learner|line|grant|bill|enrolment)-\d|section-\d|programme|\besc\b|PHP|\d{4}-\d\d-\d\d/);
    if (['left-early', 'enrolled-twice'].includes(name)) await shot('vouchers-' + name);
  }
  for (const [name, code, words] of notes) {
    await plant(on, name);
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), 'No mistakes found', name);
    assert.match(await on(`.finding.Info[data-code="${code}"]`).textContent(), words);
  }
  await moneyAndChildren(on, shot);
  const clean = async () => {
    await tab('vouchers');
    await on('#plant-none').click();
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), 'No mistakes found');
    assert.equal(await on('.finding.Error, .finding.Warning').count(), 0);
    for (const [, code] of notes) assert.equal(await on(`.finding[data-code="${code}"]`).count(), 0, code);
  };
  await clean();
  const plantable = await on('.choices button').count() - 1;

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
  assert.match(await back.textContent(), /Parol, Carlito K.*₱8,000\.00 was reversed/);
  await shot('voucher-taken-back');
  await on('#undo').click();
  await clean();

  await realSystem(on, frame, shot, tab, width, pictures);
  await tab('needs');
  assert.ok(await on('.list h3').count() > 0);
  assert.ok(await on('#real-works li').count() > 5);
  assert.ok(await on('#page-works li').count() > 5);
  const open = await on('#open').textContent();
  for (const words of [/107 hidden cases: 102 matched, 1 did not, 3 could not run and 1 was withdrawn/, /Nobody here has read the signed order/,
    /^What is not doneNo real school has used it yet/, /DepEd has not seen or approved/, /Planted mistakes are not a score/, /No lawyer has read it for the privacy of minors/]) assert.match(open, words);
  assert.match(await on('.top').textContent(), /None of these is urgent/);
  assert.match(await on('#page-works').textContent(), new RegExp(`There are ${plantable} cases to plant`));
  await shot('needs');
  await tab('home');
  assert.equal(await on('.steps [aria-label="Done"]').count(), 6);
  await on('#today').fill('2027-09-20');
  await on('#move-today').click();
  assert.match(await on('#last').textContent(), /20 September 2027/);
  await shot('home-done');
  await tab('forms');
  assert.match(await on('#paper').textContent(), /Month: September 2027.*School days: 0/s);
  await on('#sheet-month').selectOption('2027-06');
  assert.match(await on('#paper').textContent(), /Month: June 2027.*School days: 18/s);
  assert.equal(await notEnrolled(on), 18);
  await sortedNames(on, tab);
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
    const waiting = widths.flatMap(width => ['light', 'dark'].map(theme => [width, theme]));
    const walker = async () => { while (waiting.length > 0) await story(browser, base, ...waiting.shift()); };
    // Two at a time. After a failure the other one still ends its story, and no new one starts.
    const ends = await Promise.allSettled([1, 2].map(() => walker().catch(error => { waiting.length = 0; throw error; })));
    const failed = ends.find(end => end.status === 'rejected');
    if (failed) throw failed.reason;
    if (!blanks) console.log('The official blanks were not tried. Give their folder with --blanks.');
  } finally {
    await browser.close();
    server.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
