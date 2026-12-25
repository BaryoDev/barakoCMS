// The voucher records, what the programmes owe, and the official forms.
const fs = require('node:fs');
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
  t.ok('forms to fill', await page.locator('#forms [data-form]').count() >= 7);
  t.is('our own sheets stand apart, with a word on what they are', [await page.locator('#forms [data-form$="-school"]').count(), await page.locator('#own-sheets [data-form]').evaluateAll(all => all.map(b => b.dataset.form)), (await t.text(page, '#own-sheets')).includes('not the official form')],
    [0, ['sf1-school', 'sf2-school', 'sf3-school', 'sf4-school', 'sf7-school'], true]);
  await o.shot('forms');
  for (const id of ['sf1-school', 'sf2-school', 'sf4-school']) {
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

async function fill(o, t, blank) {
  const { page } = o;
  if (blank) await page.setInputFiles('#blank', blank);
  await t.press(page, 'form button[type=submit]');
  await page.waitForSelector('#download');
  const [download] = await Promise.all([page.waitForEvent('download'), page.click('#download')]);
  await t.quiet(page);
  const bytes = fs.readFileSync(await download.path());
  t.is('the download is a file of the office programs', bytes.subarray(0, 2).toString(), 'PK');
  const name = download.suggestedFilename();
  t.ok(`its name holds no child, and says when it is ours: ${name}`, (blank ? /^(BEEF|LIS|SF\d)[\w-]*-2027-2028\.(xlsx|docx|zip)$/ : /^SF\d-school-sheet-2027-2028\.xlsx$/).test(name));
}

module.exports = { vouchers, officialForms };
