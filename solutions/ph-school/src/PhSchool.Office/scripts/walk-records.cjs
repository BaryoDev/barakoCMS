// The voucher records, what the programmes owe, and the official forms.
const fs = require('node:fs');
const path = require('node:path');

async function vouchers(world, t) {
  for (const role of ['registrar', 'auditor']) {
    const o = await t.office(role);
    const { page } = o;
    const api = await t.signInToApi('sample-one', role);
    await o.tab('Vouchers');
    await page.fill('#as-of', '2027-12-01');
    await t.quiet(page);
    const answer = await api.get('/api/schools/vouchers/check?schoolYear=2027&asOf=2027-12-01');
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

async function officialForms(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await o.tab('Official forms');
  t.ok('forms to fill', await page.locator('#forms [data-form]').count() >= 7);
  await o.shot('forms');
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
  }
  await page.setInputFiles('#blank', { name: 'not a form.xlsx', mimeType: 'application/octet-stream', buffer: Buffer.from('nothing') });
  await t.press(page, 'form button[type=submit]');
  t.ok('a wrong file is refused calmly', (await t.text(page, 'form .message')).length > 20);
  o.refusals = 1;
  await o.end();
}

async function fill(o, t, blank) {
  const { page } = o;
  await page.setInputFiles('#blank', blank);
  await t.press(page, 'form button[type=submit]');
  await page.waitForSelector('#download');
  const [download] = await Promise.all([page.waitForEvent('download'), page.click('#download')]);
  await t.quiet(page);
  const bytes = fs.readFileSync(await download.path());
  t.is('the download is a workbook', bytes.subarray(0, 2).toString(), 'PK');
  t.ok('its name holds no child', /^SF[\w-]+-2027-2028\.xlsx$/.test(download.suggestedFilename()));
}

module.exports = { vouchers, officialForms };
