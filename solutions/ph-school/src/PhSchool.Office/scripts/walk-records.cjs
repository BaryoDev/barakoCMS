// The voucher records, what the programmes owe, and the official forms.
const fs = require('node:fs');
const { hands, schoolOfToday } = require('./hands.cjs');
const path = require('node:path');

async function vouchers(world, t) {
  for (const role of ['registrar', 'auditor']) {
    const o = await t.office(role);
    const { page } = o;
    const api = await t.signInToApi('sample-one', role);
    await o.tab('Vouchers');
    // What this page was told, since the other width adds bills meanwhile.
    const told = page.waitForResponse(r => r.url().includes('/vouchers/check?') && r.url().includes('asOf=2027-12-01') && r.ok());
    await page.fill('#as-of', '2027-12-01');
    const answer = await (await told).json();
    await t.quiet(page);
    t.ok('the check finds something', answer.findings.length > 0);
    t.is(`${role}: findings`, await page.locator('.finding').evaluateAll(all => all.map(f => f.dataset.code).sort()), answer.findings.map(f => f.code).sort());
    t.ok(`${role}: what was checked, and the counts`, (await t.text(page, '#check-counts')).startsWith(`Checked ${answer.checked.billingLines} billing line${answer.checked.billingLines === 1 ? '' : 's'} of ${answer.checked.billings} bill${answer.checked.billings === 1 ? '' : 's'} against ${answer.checked.enrolments} enrolment${answer.checked.enrolments === 1 ? '' : 's'}. ${answer.errors} mistake`));
    t.ok(`${role}: no ids in the sentences`, !/[0-9a-f]{8}-[0-9a-f]{4}/.test(await t.text(page, '#check')));
    await o.shot('check');
    if (role === 'registrar') {
      await t.press(page, '[data-part=billings]');
      const lines = (await api.all('billing-line')).filter((l, i, all) => l.data.Statement === all[0].data.Statement);
      await t.press(page, `[data-billing="${lines[0].data.Statement}"]`);
      t.is('lines of the billing', await page.locator('#table-billing-line tbody tr').count(), lines.length);
      t.ok('the sum of the lines', (await t.text(page, '#billed-total')).includes(t.peso(lines.reduce((sum, l) => sum + Math.round(l.data.Amount * 100), 0) / 100)));
      await o.shot('billing');
    }
    await o.end();
  }
  const o = await t.office('cashier');
  await o.tab('Vouchers');
  const api = await t.signInToApi('sample-one', 'cashier');
  await t.press(o.page, '[data-part=owed]');
  await o.page.fill('#as-of', '2027-12-01');
  await t.quiet(o.page);
  t.is('owed by the programmes', await t.text(o.page, '#still-owed'), t.peso((await api.get('/api/schools/assistance?schoolYear=2027&asOf=2027-12-01')).total.owes));
  await o.shot('owed');
  await o.end();
}

const sampleSection = async page => (await page.locator('[data-field=sectionId] option').allInnerTexts()).find(x => x.includes('Sample Narra'));

async function officialForms(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await o.tab('Official forms');
  t.is('no form is left that cannot be filled', await page.locator('#not-yet').count(), 0);
  t.ok('forms to fill', await page.locator('#forms [data-form]').count() >= 7);
  t.is('our own sheets stand apart, with a word on what they are', [await page.locator('#forms [data-form$="-school"]').count(), await page.locator('#own-sheets [data-form]').evaluateAll(all => all.map(b => b.dataset.form)), (await t.text(page, '#own-sheets')).includes('not the official form')],
    [0, ['sf1-school', 'sf2-school', 'sf3-school', 'sf4-school', 'sf7-school'], true]);
  await o.shot('forms');
  for (const id of ['sf1-school', 'sf2-school', 'sf3-school', 'sf4-school', 'sf7-school']) {
    await t.press(page, `[data-form="${id}"]`);
    t.is(`${id} asks for no file and says it is ours`, [await page.locator('#blank').count(), (await t.text(page, '#not-official')).includes('It is not the official form')], [0, true]);
    if (await page.locator('[data-field=sectionId]').count()) await o.field('sectionId', { label: await sampleSection(page) });
    if (await page.locator('[data-field=month]').count()) await o.field('month', { label: 'July 2027' });
    await fill(o, t);
    await o.shot(id);
    await t.press(page, '#back');
  }
  await t.press(page, '[data-form="sf10-jhs"]');
  await t.press(page, 'form button[type=submit]');
  await o.field('learnerId', (await t.offered(page, 'learnerId', 'HalimbawaA'))[0]);
  await t.press(page, 'form button[type=submit]');
  t.ok('it asks for the blank', (await t.text(page, '#result')).includes('Choose the blank'));
  await o.shot('no-blank');
  const blanks = process.env.PHSCHOOL_BLANKS;
  if (blanks) {
    await fill(o, t, path.join(blanks, 'sf10-jhs.xlsx'));
    t.ok('the four quarters are told', (await t.text(page, '#result')).includes('Four quarters') || await page.locator('#result details').count());
    await o.shot('sf10');
    await t.press(page, '#back');
    await t.press(page, '[data-form=sf6]');
    await fill(o, t, path.join(blanks, 'sf6.xlsx'));
    await o.shot('sf6');
    const whole = [['lis-private-2015', 'lis-private-2015.xlsx', 'The whole school'], ['lis-private-2015', 'lis-private-2015.xlsx', null], ['sf5', 'sf5.xlsx', null]];
    for (const [id, file, label] of whole) {
      await t.press(page, '#back');
      await t.press(page, `[data-form="${id}"]`);
      const asked = page.waitForRequest(`**/forms/${id}/check*`);
      await o.field('sectionId', { label: label ?? await sampleSection(page) });
      await fill(o, t, path.join(blanks, file));
      t.is(`${id} is asked for ${label ?? 'a section'}`, [...new URL((await asked).url()).searchParams.keys()], [label ? 'schoolYear' : 'sectionId']);
      await o.shot(label ? `${id}-school` : id);
    }
    await t.press(page, '#back');
    await t.press(page, '[data-form="beef"]');
    await o.field('learnerId', (await t.offered(page, 'learnerId', 'HalimbawaA'))[0]);
    await fill(o, t, path.join(blanks, 'beef.docx'));
    await o.shot('beef');
    await t.press(page, '#back');
    await t.press(page, '[data-form=sf6]');
  }
  await page.setInputFiles('#blank', { name: 'not a form.xlsx', mimeType: 'application/octet-stream', buffer: Buffer.from('nothing') });
  await t.press(page, 'form button[type=submit]');
  t.ok('a wrong file is refused calmly', (await t.text(page, 'form .message')).length > 20);
  o.refusals = 1;
  await o.end();
}

async function fill(o, t, blank, official = blank) {
  const { page } = o;
  if (blank) await page.setInputFiles('#blank', blank);
  await t.press(page, 'form button[type=submit]');
  await page.waitForSelector('#download');
  const [download] = await Promise.all([page.waitForEvent('download'), page.click('#download')]);
  await t.quiet(page);
  const saved = await download.path();
  const bytes = fs.readFileSync(saved);
  t.is('the download is a file of the office programs', bytes.subarray(0, 2).toString(), 'PK');
  const name = download.suggestedFilename();
  t.ok(`its name holds no child, and says when it is ours: ${name}`, (official ? /^(BEEF|LIS|SF\d)[\w-]*-20\d\d-20\d\d\.(xlsx|docx|zip)$/ : /^SF\d-school-sheet-2027-2028\.xlsx$/).test(name));
  return saved;
}

const TRACK = 'Sample Track, Sample Strand';

// A school with a section of Grade 12, typed in by the registrar, in which one learner passed and one did not.
async function gradeTwelve(world, t) {
  const at = await schoolOfToday(world, t, 'dose');
  const { api, teacher, made, year, terms, Teacher, enrol } = await hands(t, at, 2026);
  await made(await t.signInToApi(at, 'principal'), 'fee-schedule-line', { SchoolYear: year, GradeLevel: 12, Code: `S${world.run}`, Name: 'Sample fee', Amount: 100, Category: 'other' });
  await made(api, 'section', { Name: `Onse ${world.run}`, GradeLevel: 11, SchoolYear: year });
  const o = await t.office('registrar', at);
  const { page } = o;
  await o.tab('Official forms');
  await t.press(page, '[data-form="sf5b-shs"]');
  t.ok('without a section of Grade 12 it says so', (await t.text(page, '#no-section')).includes('This form is for Grade 12'));
  await o.tab('School set-up');
  await t.press(page, '[data-part=sections]');
  await t.press(page, '[data-add=section]');
  await o.field('Name', `Dose ${world.run}`);
  await o.field('GradeLevel', { label: 'Grade 12' });
  await o.field('TrackStrand', TRACK);
  t.ok('the track and strand is explained', (await page.locator('.panel').innerText()).includes('Only for Grade 11 and Grade 12'));
  await o.shot('track-and-strand');
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  const section = (await api.get(`/api/contents?contentType=section&filter[GradeLevel][eq]=12&pageSize=100`)).items[0];
  t.is('it is kept as typed', section.data.TrackStrand, TRACK);
  t.ok('and stands in the list of sections', (await t.text(page, '#table-section')).includes(TRACK));

  const subject = await made(api, 'subject', { Name: `Zampol ${world.run}`, Code: `s${world.run}` });
  const cls = await made(api, 'class', { Subject: subject, Section: section.id, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'shs-core' });
  const learners = await enrol(section.id, 12, ['Amihan', 'Bayani'].map(name => `${name}${world.run}`));
  for (const [i, Enrolment] of learners.entries()) for (const Term of terms) await made(api, 'outside-grade', { Class: cls, Term, Enrolment, School: 'Kunwari School of Nowhere', Grade: [90, 65][i], Evidence: 'Sample report card' });
  for (const term of terms) t.is('locked', (await teacher.ask('POST', `/api/schools/classes/${cls}/terms/${term}/lock`, {})).status, 200);
  return o;
}

const SENIOR = [['sf5a-shs', 'shsf1-7.xlsx', [11, 12]], ['sf5b-shs', 'shsf1-7.xlsx', [12]], ['sf6-shs', 'shsf1-7.xlsx'], ['sf10-shs', 'sf10-shs.xlsx'], ['sf10-sshs-2026', 'sf10-sshs-2026.xlsx']];

async function seniorForms(world, t) {
  const blanks = process.env.PHSCHOOL_BLANKS;
  if (!blanks) { console.log(`${world.width} NOT WALKED: the forms of senior high school, without PHSCHOOL_BLANKS`); return; }
  const o = await gradeTwelve(world, t);
  const { page } = o;
  // As narrow as the phones people have.
  if (world.width < 600) await page.setViewportSize({ width: 360, height: 800 });
  await o.tab('Official forms');
  let before = null;
  for (const [id, file, grades] of SENIOR) {
    await t.press(page, `[data-form="${id}"]`);
    t.is(`${id}: a file that was chosen for its neighbour is still chosen`, (await t.text(page, '#chosen')).trim(), before === file ? `Chosen: ${file}` : 'No file chosen yet.');
    if (grades) {
      const offered = (await page.locator('[data-field=sectionId] option').allInnerTexts()).filter(x => x.startsWith('Grade'));
      t.is(`${id} is offered only for its grade levels`, offered.map(x => Number(x.split(' ')[1])), grades);
      await o.field('sectionId', { label: `Grade 12 Dose ${world.run}` });
    }
    if (id.startsWith('sf10')) await o.field('learnerId', (await t.offered(page, 'learnerId', `Amihan${world.run}`))[0]);
    const saved = await fill(o, t, before === file ? null : path.join(blanks, file), id);
    if (process.env.WALK_KEEP) fs.copyFileSync(saved, path.join(process.env.WALK_KEEP, `${id}-${world.width}.xlsx`));
    before = file;
    const empty = await page.locator('#left-blank tbody tr').evaluateAll(rows => rows.map(r => [...r.children].map(c => c.innerText.trim())));
    t.ok(`${id} says what stays empty, and why`, empty.length > 0 && empty.every(r => r.every(Boolean)));
    t.is(`${id} says each reason once`, new Set(empty.map(r => r[0])).size, empty.length);
    t.is(`${id}: nothing sticks out of the page`, await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), 0);
    t.is(`${id}: every reason has room to be read`, await page.locator('#left-blank tbody tr td:last-child').evaluateAll(all => all.filter(c => c.getBoundingClientRect().width < 180).length), 0);
    await o.shot(id);
    await t.press(page, '#back');
  }
  await o.end();
}

module.exports = { vouchers, officialForms, seniorForms };
