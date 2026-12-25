const { hands } = require('./hands.cjs');

// The principal and the registrar: a second section and a fee, and moving, transferring, dropping and completing.
async function add(o, t, type, fields) {
  const { page } = o;
  await t.press(page, `[data-add="${type}"]`);
  for (const [name, value] of Object.entries(fields)) await o.field(name, value);
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
}

async function principal(world, t) {
  const o = await t.office('principal');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'principal');
  t.is('tabs of a principal', await page.locator('#tabs a').allInnerTexts(), ['Learners', 'Enrolment', 'Payments', 'Balances', 'Vouchers', 'Classes', 'Report cards', 'Attendance', 'School set-up']);
  t.is('a principal adds no learner', await page.locator('#add-learner').count(), 0);
  await page.fill('#search', 'HalimbawaA');
  await t.press(page, '#learners button');
  t.is('and changes none', await page.locator('#edit-details, [data-step], #list-guardian [data-add]').count(), 0);
  await o.shot('learner');
  await o.tab('Payments');
  await page.fill('#search', 'HalimbawaA');
  await t.press(page, '#learners button');
  t.is('a principal posts nothing', await page.locator('#pay, #other, [data-void]').count(), 0);

  await o.tab('School set-up');
  t.is('three terms', await page.locator('#table-school-term tbody tr').count(), 3);
  await o.shot('years');
  await t.press(page, '[data-part=sections]');
  await add(o, t, 'section', { Name: `Sample ${world.run}`, GradeLevel: { label: 'Grade 8' }, Capacity: '30' });
  t.ok('the section is listed', (await t.text(page, '#table-section')).includes(`Grade 8 Sample ${world.run}`));
  await o.shot('sections');
  await t.press(page, '[data-add=class]');
  await o.shot('add-class');
  await t.press(page, '[data-part=fees]');
  t.ok('leaving a form nobody typed in asks nothing', !o.log.dialog);
  await add(o, t, 'fee-schedule-line', { GradeLevel: { label: 'Grade 8' }, Code: `S${world.run}`, Name: 'Sample fee', Amount: '1,234.50', Category: { label: 'Other' } });
  const fees = (await api.get('/api/contents?contentType=fee-schedule-line&filter[GradeLevel][eq]=8&pageSize=100')).items;
  t.is('the fee as saved', fees.find(f => f.data.Code === `S${world.run}`)?.data.Amount, 1234.5);
  t.is('fees of the level together', (await page.locator('#fee-totals tbody tr', { hasText: 'Grade 8' }).locator('td').innerText()).trim(), t.peso(fees.reduce((sum, f) => sum + Math.round(f.data.Amount * 100), 0) / 100));
  await page.locator('#table-fee-schedule-line tr', { hasText: `S${world.run}` }).locator('button').click();
  await t.quiet(page);
  t.is('the form holds what is saved', await page.inputValue('[data-field=Amount]'), '1234.50');
  await o.field('Amount', '1,000');
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  await o.shot('fees');
  for (const part of ['papers', 'programmes', 'profile', 'increase']) {
    await t.press(page, `[data-part=${part}]`);
    await o.shot(part);
  }
  await o.end();
}

// A learner with an application, made through the API so the walk is about the steps that follow.
async function applied(api, name, level, section, year) {
  const learner = (await api.ask('POST', '/api/contents', { contentType: 'learner', data: { LastName: name, FirstName: 'Subok', Sex: 'male', BirthDate: '2015-03-04' } })).body.id;
  await api.ask('POST', '/api/contents', { contentType: 'enrolment', data: { Learner: learner, SchoolYear: year, GradeLevel: level, Origin: 'new', Section: section } });
  return learner;
}

async function leaving(world, t) {
  const api = await t.signInToApi('sample-one', 'registrar');
  const cashier = await t.signInToApi('sample-one', 'cashier');
  const year = (await api.get('/api/contents?contentType=school-year&filter[StartYear][eq]=2027')).items[0].id;
  const narra = (await api.get('/api/contents?contentType=section&filter[GradeLevel][eq]=7&pageSize=100')).items[0].id;
  const other = await api.ask('POST', '/api/contents', { contentType: 'section', data: { Name: `Moved ${world.run}`, GradeLevel: 7, SchoolYear: year } });
  t.is('a second section', other.status, 200);
  const names = ['Una', 'Dalawa', 'Tatlo', 'Apat'].map(n => `Kunwari${n}${world.run}`);
  for (const name of names) await applied(api, name, 7, narra, year);
  t.is('charged', (await cashier.ask('POST', '/api/schools/assessments', { schoolYear: 2027, gradeLevel: 7, on: '2027-06-10' })).status, 200);

  const o = await t.office('registrar');
  const { page } = o;
  const status = () => page.getAttribute('#this-year [data-status]', 'data-status');
  const step = async (id, values) => {
    await t.press(page, `[data-step=${id}]`);
    for (const [field, value] of Object.entries(values)) await o.field(field, value);
    await t.press(page, '#this-year button[type=submit]');
    await t.saved(page);
    return status();
  };
  const open = async name => {
    await o.tab('Learners');
    await page.fill('#search', name);
    await t.press(page, '#learners button');
  };
  const steps = [['TransferredOut', { on: '2027-08-02', reason: 'Moved to another made-up town' }], ['Dropped', { on: '2027-08-03', reason: 'Sample reason' }], ['Completed', { on: '2028-04-07' }], ['Cancelled', { on: '2027-07-01', reason: 'Sample reason' }]];
  for (const [i, [to, values]] of steps.entries()) {
    await open(names[i]);
    t.is(`${to} starts enrolled`, await step('Enrolled', { on: '2027-06-14' }), 'Enrolled');
    if (i === 0) {
      await t.press(page, 'text="Move to another section"');
      await o.field('Section', { label: (await page.locator('[data-field=Section] option').allInnerTexts()).find(x => x.includes(`Moved ${world.run}`)) });
      await o.field('MovedOn', '2027-06-21');
      await t.press(page, '#this-year button[type=submit]');
      await t.saved(page);
      t.ok('the section changed on that day', new RegExp(`Moved ${world.run}[^]*In this section since\\s+21 Jun 2027`).test(await t.text(page, '#this-year .facts')));
      await t.press(page, '#move-day');
      await o.field('MovedOn', '2027-06-28');
      await t.press(page, '#this-year .panel button[type=submit]');
      await t.saved(page);
      t.ok('and the day can be put right', (await t.text(page, '#this-year .facts')).includes('28 Jun 2027'));
    }
    if (to === 'Completed') {
      await t.press(page, '[data-step=Completed]');
      await o.field('on', values.on);
      await page.click('#this-year .panel button[type=submit]');
      t.ok('completing asks once more', (await t.text(page, '#this-year .message')).includes('Is the school year over for this learner?'));
      await o.shot('complete');
      await page.click('#this-year .panel button:text("Cancel")');
    }
    t.is(`the screen after ${to}`, await step(to, values), to);
    const found = (await api.get(`/api/contents?contentType=learner&filter[LastName][eq]=${names[i]}`)).items[0].id;
    t.is(`the server after ${to}`, (await api.get(`/api/schools/learners/${found}/record`)).enrolments[0].status, to);
    if (to === 'Dropped') await o.shot('dropped');
    if (to === 'Completed') {
      await t.press(page, '#undo-completion');
      await o.field('reason', 'Sample: the wrong learner');
      await o.shot('undo-completion');
      await t.press(page, '#this-year .panel button[type=submit]');
      await t.saved(page);
      t.is('a completion is taken back', [await status(), (await api.get(`/api/schools/learners/${found}/record`)).enrolments[0].status], ['Enrolled', 'Enrolled']);
      t.is('and can be made again', await step(to, values), to);
    }
  }
  await papersAndHealth(o, t, api, world, open, names[2]);
  await open(names[3]);
  t.ok('a cancelled learner can apply again', await page.locator('[data-field=GradeLevel]').count());
  await o.end();
}

async function papersAndHealth(o, t, api, world, open, name) {
  const { page } = o;
  await o.tab('School set-up');
  await t.press(page, '[data-part=papers]');
  await add(o, t, 'document-requirement', { Code: `s${world.run}`, Name: `Sample paper ${world.run}`, NeededFor: { index: 1 }, Blocks: { label: 'No' } });
  const learner = await open(name).then(() => page.evaluate(() => history.state.with.learner));
  const paper = page.locator(`[data-paper="s${world.run}"]`);
  t.is('a new paper is missing', await paper.locator('[aria-pressed=true]').innerText(), 'Missing');
  const saved = async () => (await api.get(`/api/contents?contentType=learner-document&filter[Learner][eq]=${learner}`)).items.map(i => i.data.Status);
  for (const [text, status] of [['Received', 'received'], ['Waived', 'waived']]) {
    await paper.locator(`text="${text}"`).click();
    await t.quiet(page);
    t.is(`the paper is ${status}`, [await paper.locator('[aria-pressed=true]').innerText(), await saved()], [text, [status]]);
  }
  await paper.locator('text="Received"').click();
  await t.quiet(page);
  await t.press(page, `[data-paper="s${world.run}"] .link`);
  await o.field('day', '2026-12-01');
  await t.press(page, '#papers form button[type=submit]');
  t.is('the day a paper came in is corrected', (await api.get(`/api/contents?contentType=learner-document&filter[Learner][eq]=${learner}`)).items.map(i => i.data.ReceivedOn), ['2026-12-01']);
  t.ok('and shown', (await paper.innerText()).includes('Came in on 1 Dec 2026'));
  await o.shot('papers-of-a-learner');
}

// A class that was forgotten, added after every other class of the section locked every term.
async function lateClass(world, t) {
  const { api, teacher, made, year, terms, Teacher } = await hands(t);
  if (!(await api.get('/api/contents/types/class')).fields.some(f => f.name === 'AcceptOpenAverages')) { console.log(`${world.width} NOT WALKED: this server does not ask about a class after the last lock`); return; }
  const Section = await made(api, 'section', { Name: `Huli ${world.run}`, GradeLevel: 7, SchoolYear: year });
  const subject = async (name, code) => made(api, 'subject', { Name: `${name} ${world.run}`, Code: `${code}${world.run}` });
  const first = await made(api, 'class', { Section, Subject: await subject('Nauna', 'n'), Teacher });
  await subject('Nahuli', 'h');
  for (const term of terms) t.is('locked', (await teacher.ask('POST', `/api/schools/classes/${first}/terms/${term}/lock`, {})).status, 200);
  const has = async () => (await api.get(`/api/contents?contentType=class&filter[Section][eq]=${Section}`)).items.map(i => i.data.AcceptOpenAverages ?? null).sort();

  const o = await t.office('registrar');
  const { page } = o;
  await o.tab('School set-up');
  await t.press(page, '[data-part=sections]');
  await t.press(page, '[data-add=class]');
  t.is('the question is no box of the form', await page.locator('[data-field=AcceptOpenAverages]').count(), 0);
  const pick = async (field, label) => { const box = page.locator(`[data-field=${field}]`); if (await box.evaluate(e => e.tagName) === 'SELECT') await box.selectOption({ label }); else await box.fill(label); };
  await pick('Section', `Grade 7 Huli ${world.run}`);
  await pick('Subject', `Nahuli ${world.run}`);
  await page.selectOption('[data-field=Teacher]', Teacher);
  const send = async () => { await page.locator('.panel button[type=submit]').click(); await t.quiet(page); };
  await send();
  o.refusals++;
  const asked = await t.text(page, '.panel .message');
  t.ok('it asks, and says what it does', asked.includes('Every term of this section is locked') && asked.includes('nobody in this section has a general average, and nobody can be promoted'));
  t.is('in plain words', /AcceptOpenAverages|true/.test(asked), false);
  await o.shot('late-class');
  await page.click('.panel .message button:text-is("Go back")');
  t.is('going back adds nothing and keeps what is chosen', [await has(), await page.locator('.panel .message').count(), await page.inputValue('[data-field=Subject]') !== ''], [[null], 0, true]);
  await send();
  o.refusals++;
  await page.click('.panel [data-sure]');
  await t.quiet(page);
  await t.saved(page);
  t.is('a yes adds it, and the yes is on record', await has(), [null, true].sort());
  await t.press(page, '[data-add=class]');
  await pick('Section', `Grade 7 Huli ${world.run}`);
  await pick('Subject', `Nahuli ${world.run}`);
  await page.selectOption('[data-field=Teacher]', Teacher);
  await send();
  o.refusals++;
  t.is('a class that is there already is refused as before', [await page.locator('.panel [data-sure]').count(), (await has()).length], [0, 2]);
  await t.press(page, '.panel .actions button:text-is("Cancel")');
  await o.end();
}

module.exports = { principal, leaving, lateClass };
