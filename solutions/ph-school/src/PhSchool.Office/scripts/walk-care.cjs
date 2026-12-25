const { chargeOnly } = require('./hands.cjs');
// What went wrong once: a value lost by a change, the wrong one of two children, money posted twice, a session left behind, a year typed wrong.
async function start(world, t) {
  const api = await t.signInToApi('sample-one', 'registrar');
  const made = async (contentType, data) => {
    const answer = await api.ask('POST', '/api/contents', { contentType, data });
    t.is(`the ${contentType} for this part is made`, answer.status, 200);
    return answer.body.id;
  };
  const year = (await api.get('/api/contents?contentType=school-year')).items.find(y => y.data.StartYear === 2027).id;
  return { api, made, year };
}

// Two children of one name, made once for all parts here.
async function twinsOf(world, t) {
  if (world.twins) return world.twins;
  const { made, year } = await start(world, t);
  world.twins = [];
  for (const [day, middle] of [['2015-01-05', 'Halimbawa'], ['2015-09-09', 'Huwaran']]) {
    const learner = await made('learner', { LastName: `Kambal${world.run}`, FirstName: 'Maria', MiddleName: middle, Sex: 'female', BirthDate: day });
    world.twins.push({ learner, enrolment: await made('enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 9, Origin: 'new' }) });
  }
  return world.twins;
}

// The adviser has left, so the list of staff does not hold the name any more.
async function keepsWhatIsStored(world, t) {
  const { api, made, year } = await start(world, t);
  const adviser = (await (await t.signInToApi('sample-one', 'teacher')).get('/api/me')).userId;
  const before = { SchoolYear: year, GradeLevel: 9, Name: `Lumang ${world.run}`, Capacity: 30, Adviser: adviser, AdviserName: 'Kunwari Guro' };
  const id = await made('section', before);
  const o = await t.office('principal');
  const { page } = o;
  // On the second page of a long list first, and then on none.
  const people = Array.from({ length: 120 }, (_, i) => ({ userId: i === 110 ? adviser : `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`, displayName: i === 110 ? 'Kunwari Guro' : `Kathang Tao ${i}`, roles: [] }));
  await page.route('**/api/schools/staff*', route => {
    const ask = new URL(route.request().url()).searchParams;
    const [size, at] = [Number(ask.get('pageSize') ?? 20), Number(ask.get('page') ?? 1)];
    return route.fulfill({ json: { items: people.slice((at - 1) * size, at * size), page: at, pageSize: size, totalItems: people.length } });
  });
  await o.tab('School set-up');
  await t.press(page, '[data-part=sections]');
  await t.press(page, `#table-section tr:has-text("${before.Name}") button`);
  t.ok('an adviser far down the list of staff is found', (await page.locator('[data-field=Adviser] option:checked').innerText()).startsWith('Kunwari Guro'));
  people.length = 0;
  await page.route('**/api/schools/staff*', route => route.fulfill({ json: { items: route.request().url().includes('ids=') ? [{ userId: adviser, displayName: 'Kunwari Guro', roles: [], worksHere: false }] : [], page: 1, pageSize: 100, totalItems: 0 } }));
  await o.tab('School set-up');
  await t.press(page, '[data-part=sections]');
  await t.press(page, `#table-section tr:has-text("${before.Name}") button`);
  t.is('the adviser who left is shown as such', await page.locator('[data-field=Adviser] option:checked').innerText(), 'Kunwari Guro, who does not work here any more');
  await o.shot('adviser-who-left');
  await o.field('Capacity', '35');
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  const sorted = data => Object.entries(data).sort();
  t.is('only the seats changed', sorted((await api.get(`/api/contents/${id}`)).data), sorted({ ...before, Capacity: 35 }));
  await o.end();
}

async function rightChild(world, t) {
  const { api, made, year } = await start(world, t);
  const twins = await twinsOf(world, t);
  const statement = await made('billing-statement', { SchoolYear: year, Program: 'sample-voucher', Number: `KAMBAL-${world.run}`, BilledOn: '2027-08-02' });
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', `Kambal${world.run}`);
  await t.quiet(page);
  const names = await page.locator('#learners tbody th').allInnerTexts();
  t.is('two of the same name are told apart', [names.length, new Set(names).size], [2, 2]);
  t.ok('by the birth date', names.join().includes('9 Sep 2015'));
  await o.shot('same-name');
  await o.tab('Vouchers');
  await t.press(page, '[data-part=billings]');
  await t.press(page, `[data-billing="${statement}"]`);
  await t.press(page, '[data-add=billing-line]');
  const options = await t.offered(page, 'Learner', `Kambal${world.run}`);
  const wanted = options.at(-1);
  t.is('two choices that read differently', [options.length, new Set(options).size], [2, 2]);
  await o.field('Learner', wanted);
  await o.field('GradeLevel', { label: 'Grade 9' });
  await o.field('Amount', '100');
  await o.field('Status', { index: 1 });
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  const line = (await api.get(`/api/contents?contentType=billing-line&filter[Statement][eq]=${statement}`)).items[0];
  t.is('the second of the two is billed', line.data.Learner, wanted.includes('9 Sep 2015') ? twins[1].learner : twins[0].learner);

  // The file is no form, so the server only has to refuse the right child.
  await o.tab('Official forms');
  await t.press(page, '[data-form="sf10-jhs"]');
  const typed = await t.offered(page, 'learnerId', `Kambal${world.run}`);
  t.is('two different names to type', new Set(typed).size, 2);
  await page.setInputFiles('#blank', { name: 'none.xlsx', mimeType: 'application/octet-stream', buffer: Buffer.from('none') });
  await o.field('learnerId', typed.find(x => x.includes('9 Sep 2015')));
  const asked = page.waitForRequest('**/forms/sf10-jhs/check*');
  await t.press(page, 'form button[type=submit]');
  t.is('the form is asked for the second', new URL((await asked).url()).searchParams.get('learnerId'), twins[1].learner);
  o.refusals++;
  await o.end();

  const c = await t.office('cashier');
  await c.page.fill('#search', `Kambal${world.run}`);
  await t.quiet(c.page);
  t.is('the cashier tells them apart too', new Set(await c.page.locator('#learners tbody th').allInnerTexts()).size, 2);
  await c.end();
}

// Two children of one name and birthday, who are on one bill.
async function twoChildren(world, t) {
  const { api, made, year } = await start(world, t);
  const principal = await t.signInToApi('sample-one', 'principal');
  if (!(await api.get('/api/contents/types/learner')).fields.some(f => f.name === 'NotTheSameAs')) { console.log(`${world.width} NOT WALKED: this server keeps no answer about two children`); return; }
  const section = await made('section', { Name: `Pareho ${world.run}`, GradeLevel: 7, SchoolYear: year });
  const statement = await made('billing-statement', { SchoolYear: year, Program: 'sample-voucher', Number: `PAREHO-${world.run}`, BilledOn: '2027-08-02' });
  const pair = [];
  for (const MiddleName of ['Halimbawa', 'Huwaran']) {
    const learner = await made('learner', { LastName: `Pareho${world.run}`, FirstName: 'Ana', MiddleName, Sex: 'female', BirthDate: '2015-02-03' });
    pair.push({ learner, enrolment: await made('enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 7, Origin: 'new', Section: section }) });
  }
  await chargeOnly(t, await t.signInToApi('sample-one', 'cashier'), pair.map(p => p.enrolment), 2027, 7);
  for (const { learner, enrolment } of pair) {
    t.is('enrolled', (await api.ask('POST', `/api/schools/enrolments/${enrolment}/steps`, { to: 'Enrolled', on: '2027-06-14', sectionId: section })).status, 200);
    await made('billing-line', { Statement: statement, Learner: learner, GradeLevel: 7, Amount: 9000, Status: 'sent' });
  }
  const button = pair.map(p => `[data-two~="${p.learner}"]`).join('');
  const theirs = page => page.locator(button);
  const askedFor = async page => (await principal.get(`/api/schools/vouchers/check?schoolYear=2027&asOf=${await page.inputValue('#as-of')}`)).findings
    .filter(f => ['VCH-PROBABLE-DUPLICATE', 'VCH-MAYBE-SAME-CHILD'].includes(f.code) && pair.every(p => f.records.some(r => r.id === p.learner))).length;

  const o = await t.office('registrar');
  const { page } = o;
  await o.tab('Vouchers');
  t.is('the check asks whether they are one child', [await askedFor(page), await theirs(page).count()], [1, 1]);
  await t.press(page, button);
  t.is('with who is asked and the day', [await page.inputValue('[data-field=ComparedBy]') !== '', /^\d{4}-\d{2}-\d{2}$/.test(await page.inputValue('[data-field=ComparedOn]'))], [true, true]);
  t.is('the two records stand beside each other', (await page.locator('[data-two-records] tbody tr').nth(2).locator('td').allInnerTexts()).sort(), ['Halimbawa', 'Huwaran']);
  t.is('and are told apart by name', new Set(await page.locator('.finding', { has: page.locator(button) }).locator('p.pair button').allInnerTexts()).size >= 2, true);
  await o.field('ComparedBy', '');
  await t.press(page, '.finding .panel button[type=submit]');
  t.is('somebody must have compared them', await page.locator('.finding .panel [aria-invalid=true]').count(), 1);
  t.is('and nothing is kept before that', (await api.get(`/api/contents/${pair[0].learner}`)).data.NotTheSameAs ?? null, null);
  await o.field('ComparedBy', 'Kunwari Tagasuri');
  await o.shot('two-children');
  await t.press(page, '.finding .panel button[type=submit]');
  await t.saved(page);
  t.is('it is not asked again', [await askedFor(page), await theirs(page).count()], [0, 0]);
  const kept = (await Promise.all(pair.map(p => api.get(`/api/contents/${p.learner}`)))).map(i => i.data);
  const at = kept.findIndex(d => d.NotTheSameAs);
  t.is('kept on one record, and nothing else changed there', [kept[at].NotTheSameAs, kept[at].ComparedBy, kept[at].LastName, kept[at].MiddleName, kept[1 - at].NotTheSameAs ?? null], [pair[1 - at].learner, 'Kunwari Tagasuri', `Pareho${world.run}`, ['Halimbawa', 'Huwaran'][at], null]);

  await o.tab('Learners');
  await page.fill('#search', `Pareho${world.run}`);
  await t.quiet(page);
  await t.press(page, `[data-learner="${pair[at].learner}"]`);
  t.ok('the record says who compared them', (await t.text(page, '#compared')).includes('by Kunwari Tagasuri on '));
  await o.shot('compared-learner');
  await t.press(page, '#edit-details');
  t.is('it is no box among the details', await page.locator('[data-field=NotTheSameAs], [data-field=ComparedBy]').count(), 0);
  await t.press(page, '#details .panel button[type=submit]');
  await t.saved(page);
  t.is('and saving the details keeps it', (await api.get(`/api/contents/${pair[at].learner}`)).data.ComparedBy, 'Kunwari Tagasuri');
  await t.press(page, '#compared-back');
  await t.press(page, '#compared .panel button[type=submit]');
  await t.saved(page);
  const after = (await api.get(`/api/contents/${pair[at].learner}`)).data;
  t.is('taken back', [after.NotTheSameAs ?? null, after.ComparedBy ?? null, after.BirthDate, await page.locator('#compared').count()], [null, null, '2015-02-03', 0]);
  await o.end();

  const head = await t.office('principal');
  await head.tab('Vouchers');
  t.is('and asked again, with no button for a role that cannot say it', [await askedFor(head.page), await head.page.locator('.finding', { hasText: `Pareho${world.run}` }).count() > 0, await head.page.locator('[data-two]').count()], [1, true, 0]);
  await head.end();
}

async function paidInParts(world, t) {
  const { api, made, year } = await start(world, t);
  const [first] = await twinsOf(world, t);
  const statement = await made('billing-statement', { SchoolYear: year, Program: 'sample-voucher', Number: `HATI-${world.run}`, BilledOn: '2027-08-02' });
  const line = await made('billing-line', { Statement: statement, Learner: first.learner, GradeLevel: 9, Amount: 1000.25, Status: 'sent' });
  const o = await t.office('cashier');
  const { page } = o;
  await o.tab('Vouchers');
  await t.press(page, '[data-part=billings]');
  await t.press(page, `[data-billing="${statement}"]`);
  t.is('nothing came in yet', [await page.locator('[data-to-come]').count(), (await t.text(page, '#billed-total')).includes('Received')], [0, false]);
  const receive = async (amount, on, status) => {
    await t.press(page, '#table-billing-line button');
    await o.field('ReceivedAmount', amount);
    await o.field('ReceivedOn', on);
    if (status) await o.field('Status', status);
    if (!status) await o.shot('first-part');
    await t.press(page, '.panel button[type=submit]');
    await t.saved(page);
  };
  await receive('400.10', '2027-09-06');
  t.is('a first part says what is still to come', await t.text(page, '[data-to-come]'), 'A first part. ₱600.15 is still to come.');
  t.ok('and the bill says what came in', (await t.text(page, '#billed-total')).includes('Received so far ₱400.10.'));
  await o.shot('paid-in-part');
  t.is('the line stays sent', (await api.get(`/api/contents/${line}`)).data.Status, 'sent');
  await receive('1000.25', '2027-10-04', { value: 'paid' });
  t.is('the rest makes it paid', [(await api.get(`/api/contents/${line}`)).data.ReceivedAmount, await page.locator('[data-to-come]').count()], [1000.25, 0]);
  await o.end();
}

async function correctedBill(world, t) {
  const { api, made, year } = await start(world, t);
  const [, second] = await twinsOf(world, t);
  const statement = await made('billing-statement', { SchoolYear: year, Program: 'sample-voucher', Number: `TAMA-${world.run}`, BilledOn: '2027-08-02', PaidOn: '2027-09-06' });
  const line = await made('billing-line', { Statement: statement, Learner: second.learner, GradeLevel: 9, Amount: 100, Status: 'paid', ReceivedAmount: 100, ReceivedOn: '2027-09-06' });
  const o = await t.office('cashier');
  const { page } = o;
  await o.tab('Vouchers');
  await t.press(page, '[data-part=billings]');
  await t.press(page, `[data-billing="${statement}"]`);
  await t.press(page, '#table-billing-line button');
  t.is('what the server writes is not asked', await page.locator('[data-field=ReceivedBefore]').count(), 0);
  await o.field('ReceivedAmount', '90.50');
  await t.press(page, '.panel button[type=submit]');
  t.ok('a paid line changes only with a reason', (await t.text(page, '.panel .message')).includes('changed only with a reason'));
  t.is('and the amount stays typed', await page.inputValue('[data-field=ReceivedAmount]'), '90.50');
  await o.field('CorrectionReason', 'Sample: the bank paper says less');
  await o.shot('correct-a-paid-line');
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  o.refusals++;
  t.is('the new amount is saved', (await api.get(`/api/contents/${line}`)).data.ReceivedAmount, 90.5);
  const before = await page.locator('[data-before]').allInnerTexts();
  t.ok('with what it was before and why', before.length === 1 && before[0].includes('100') && before[0].includes('Sample: the bank paper says less'));
  t.ok('and no id', !/[0-9a-f]{8}-[0-9a-f]{4}/.test(before.join()));
  await o.shot('corrected-line');
  await o.end();
}

// The server saves, the answer never arrives, the person changes something and presses again.
async function postedOnce(world, t) {
  const { learner, enrolment } = (await twinsOf(world, t))[1];
  const o = await t.office('cashier');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'cashier');
  const entries = async () => (await api.get(`/api/contents?contentType=ledger-entry&filter[Enrolment][eq]=${enrolment}&pageSize=100`)).items.map(i => i.data);
  const loseOne = async where => {
    let lost = 0;
    await page.route(where, async route => {
      if (route.request().method() !== 'POST' || lost++) return route.continue();
      await route.fetch();
      return route.abort();
    });
  };
  await page.fill('#search', `Kambal${world.run}`);
  await t.press(page, `[data-learner="${learner}"]`);
  await page.waitForSelector('#pay');

  await loseOne('**/payments');
  await t.press(page, '#pay');
  await o.field('amount', '150');
  await o.field('paidOn', '2027-07-05');
  await t.press(page, '#working button[type=submit]');
  await o.field('description', 'changed after the answer was lost');
  for (let i = 0; i < 2 && await page.locator('#working form').count(); i++) await t.press(page, '#working button[type=submit]');
  t.is('the payment is posted once', (await entries()).map(e => e.Amount), [150]);
  t.ok('and the screen shows it', (await t.text(page, '#posted')).includes('₱150.00 is posted'));
  t.ok('and says the change came too late', (await t.text(page, '#view')).includes('saved the first time'));
  await o.shot('answer-lost');
  await page.unroute('**/payments');

  await loseOne('**/api/contents');
  await t.press(page, '#other');
  await o.field('Kind', { label: 'Extra charge' });
  await o.field('Amount', '40');
  await o.field('EntryDate', '2027-07-05');
  await o.field('ReferenceNumber', `K-${world.run}`);
  await o.field('Description', 'Sample');
  await t.press(page, '#working button[type=submit]');
  await o.field('Description', 'Sample again');
  for (let i = 0; i < 2 && await page.locator('#working form').count(); i++) await t.press(page, '#working button[type=submit]');
  t.is('the charge is posted once', (await entries()).filter(e => e.Kind === 'charge').length, 1);
  await page.unroute('**/api/contents');

  await loseOne('**/void');
  await t.press(page, '[data-void]');
  await o.field('voidedOn', '2027-07-06');
  await o.field('reason', 'Sample');
  await t.press(page, '#working button[type=submit]');
  await t.press(page, '#working button:text("Cancel")');
  t.is('leaving the form shows what was saved', await page.locator('#lines tr.off').count(), 1);
  t.is('the void is there once', (await entries()).filter(e => e.Kind === 'void').length, 1);
  await page.unroute('**/void');
  o.refusals = (await page.evaluate(() => performance.getEntriesByType('resource').filter(e => e.responseStatus === 422).length));
  o.log.console = o.log.console.filter(m => !m.includes('ERR_FAILED'));
  await o.end();
}

// The other learner is not named: whose receipt it is, is not for everybody at the window.
async function usedReceipt(world, t) {
  const twins = await twinsOf(world, t);
  const o = await t.office('cashier');
  const { page } = o;
  for (const { learner } of twins) {
    await o.tab('Payments');
    await page.fill('#search', `Kambal${world.run}`);
    await t.press(page, `[data-learner="${learner}"]`);
    await t.press(page, '#pay');
    await o.field('amount', '5');
    await o.field('paidOn', '2027-07-07');
    await o.field('receiptNumber', `TWICE-${world.run}`);
    await t.press(page, '#working button[type=submit]');
  }
  const note = await t.text(page, '#receipt-used');
  t.ok('a receipt number of another learner is told', note.includes(`TWICE-${world.run} is already used`) && note.includes('₱5.00 on 7 Jul 2027'));
  t.ok('without the name', !note.includes('Kambal'));
  o.refusals = 1;
  await o.end();
}

async function steppedOnce(world, t) {
  const { made, year } = await start(world, t);
  const learner = await made('learner', { LastName: `Hakbang${world.run}`, FirstName: 'Subok', Sex: 'female', BirthDate: '2015-01-05' });
  const enrolment = await made('enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 9, Origin: 'new' });
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', `Hakbang${world.run}`);
  await t.press(page, `[data-learner="${learner}"]`);
  await t.press(page, '[data-step=Cancelled]');
  let lost = 0;
  await page.route('**/steps', async route => {
    if (lost++) return route.continue();
    await route.fetch();
    return route.abort();
  });
  await o.field('reason', 'Sample');
  await t.press(page, '#this-year .panel button[type=submit]');
  await o.field('reason', 'Another reason');
  await t.press(page, '#this-year .panel button[type=submit]');
  t.is('the step was taken', await page.getAttribute('#this-year [data-status]', 'data-status'), 'Cancelled');
  t.ok('and the screen says it was the first time', (await t.text(page, '#view')).includes('saved the first time'));
  const { data } = await (await t.signInToApi('sample-one', 'registrar')).get(`/api/contents/${enrolment}`);
  t.is('with the first reason', data.LeaveReason, 'Sample');
  o.refusals = 1;
  o.log.console = o.log.console.filter(m => !m.includes('ERR_FAILED'));
  await o.end();
}

async function strangeDates(world, t) {
  const { learner, enrolment } = (await twinsOf(world, t))[0];
  const o = await t.office('cashier');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'cashier');
  const count = async () => (await api.get(`/api/contents?contentType=ledger-entry&filter[Enrolment][eq]=${enrolment}`)).totalItems;
  await page.fill('#search', `Kambal${world.run}`);
  await t.press(page, `[data-learner="${learner}"]`);
  await t.press(page, '#pay');
  await o.field('amount', '60');
  const had = await count();
  await o.field('paidOn', '2072-07-01');
  await page.click('#working button[type=submit]');
  await t.quiet(page);
  t.ok('a strange date is asked about', (await t.text(page, '#working')).includes('Is 1 Jul 2072 right?'));
  t.is('and nothing is posted before the answer', await count(), had);
  await o.shot('strange-date');
  await page.click('[data-sure]');
  await t.quiet(page);
  t.ok('the server refuses such a year', (await t.text(page, '#working .message')).includes('not one for school year 2027-2028'));
  o.refusals = 1;
  await o.field('paidOn', '2028-05-01');
  await page.click('#working button[type=submit]');
  await page.click('[data-sure]');
  await t.saved(page);
  t.is('yes posts a day after the school year', await count(), had + 1);
  await t.press(page, '#pay');
  t.ok('the next form does not take the date over', !(await page.inputValue('[data-field=paidOn]')).startsWith('2028'));
  await o.end();
}

// One reading and one payment are told that the office is busy, as every computer behind one address can be.
async function busyOffice(world, t) {
  const { learner, enrolment } = (await twinsOf(world, t))[0];
  const o = await t.office('cashier');
  const { page } = o;
  const seen = [];
  const busyOnce = where => {
    let told = false;
    return page.route(where, route => {
      seen.push(route.request().headers()['idempotency-key'] ?? null);
      if (told) return route.continue();
      told = true;
      return route.fulfill({ status: 429, headers: { 'Retry-After': '2' }, body: '' });
    });
  };
  await busyOnce('**/learners/search');
  await page.fill('#search', `Kambal${world.run}`);
  await page.waitForSelector('#busy:not([hidden])');
  t.ok('the wait is told with its seconds', /^The office is busy, trying again in \d seconds?\.$/.test((await t.text(page, '#busy-seconds')).trim()));
  await o.shot('busy');
  await page.waitForSelector(`[data-learner="${learner}"]`);
  t.is('a search goes on by itself', seen.length, 2);
  t.is('and the line is gone', await page.locator('#busy').isVisible(), false);
  await t.press(page, `[data-learner="${learner}"]`);

  seen.length = 0;
  await busyOnce('**/payments');
  const api = await t.signInToApi('sample-one', 'cashier');
  const count = async () => (await api.get(`/api/contents?contentType=ledger-entry&filter[Enrolment][eq]=${enrolment}`)).totalItems;
  const had = await count();
  await t.press(page, '#pay');
  await o.field('amount', '7');
  await o.field('paidOn', '2027-07-08');
  await t.press(page, '#working button[type=submit]');
  await t.saved(page);
  t.is('a payment is sent again under its own key', [seen.length, seen[0] === seen[1], Boolean(seen[0])], [2, true, true]);
  t.is('and posted once', await count(), had + 1);
  await page.unroute('**/payments');

  await page.route('**/statement*', async route => { await new Promise(next => setTimeout(next, 5500)); await route.continue(); }, { times: 1 });
  await page.fill('#as-of', '2027-08-01');
  await page.locator('#as-of').dispatchEvent('change');
  await page.waitForSelector('#busy:not([hidden])');
  t.ok('a slow answer is told', (await t.text(page, '#busy-seconds')).includes('takes long to answer'));
  await t.quiet(page);
  t.is('and the line goes', await page.locator('#busy').isVisible(), false);
  o.refusals = 2;
  await o.end();
}

// A whole office is one address to the server, so what one person asks for has to stay small.
async function fewRequests(world, t) {
  let asked = [];
  const cost = async (o, run) => { const before = o.log.urls.length; await run(); await t.quiet(o.page); asked = o.log.urls.slice(before).map(u => new URL(u)).map(u => `${u.pathname} ${u.searchParams.get('contentType') ?? ''}`.trim()); return asked.length; };
  const within = (what, n, most) => t.ok(`${what} takes ${n} requests, at most ${most}`, n > 0 && n <= most);
  for (const [role, most] of [['registrar', 13], ['cashier', 6]]) {
    const o = await t.office(role);
    within(`finding and opening a learner as ${role}`, await cost(o, async () => { await o.page.fill('#search', 'HalimbawaA'); await t.press(o.page, '#learners button'); await o.page.waitForSelector('#learner-name, #pay'); }), most);
    await o.end();
  }
  const o = await t.office('teacher');
  within('opening a class', await cost(o, () => t.press(o.page, '#classes tr:has-text("Sample Narra") button')), 8);
  within('another term', await cost(o, () => t.press(o.page, '[data-term="2"]')), 1);
  await cost(o, () => t.press(o.page, '[data-term="1"]'));
  t.is('back to the first term asks nothing', asked, []);
  await o.end();
}

async function measuredWrong(world, t) {
  const { api, made, year } = await start(world, t);
  const learner = await made('learner', { LastName: `Sukat${world.run}`, FirstName: 'Subok', Sex: 'male', BirthDate: '2015-01-05' });
  const enrolment = await made('enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 9, Origin: 'new' });
  await made('health-record', { Enrolment: enrolment, MeasuredOn: '2027-07-01', WeightKg: 130, HeightCm: 35 });
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', `Sukat${world.run}`);
  await t.press(page, `[data-learner="${learner}"]`);
  await t.press(page, '#measurings button:text("Change")');
  await o.field('WeightKg', '35');
  await page.click('#measurings button[type=submit]');
  await t.quiet(page);
  t.ok('a strange height is asked about', (await t.text(page, '#measurings .message')).includes('Is 35 cm right?'));
  await o.shot('strange-height');
  await page.click('#measurings .message button >> nth=0');
  await o.field('HeightCm', '130');
  await t.press(page, '#measurings button[type=submit]');
  await page.waitForSelector('#measurings .done');
  const rows = (await api.get(`/api/schools/learners/${learner}/health`)).measurings;
  t.is('the measuring is corrected and not added', rows.map(r => [r.weightKg, r.heightCm]), [[35, 130]]);
  await o.end();
}

// Reload while locked, then somebody else signs in, here of another school.
async function anotherPerson(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await page.evaluate(() => { const kept = JSON.parse(sessionStorage.getItem('school-office')); sessionStorage.setItem('school-office', JSON.stringify({ ...kept, refresh: '' })); });
  await page.reload();
  await page.waitForSelector('[data-field=password]');
  await page.fill('[data-field=school]', 'sample-two');
  await page.fill('[data-field=username]', 'cashier@sample-two.example');
  await page.fill('[data-field=password]', world.password);
  await page.keyboard.press('Enter');
  await page.waitForSelector('#tabs a');
  await t.quiet(page);
  t.is('one sign-in is enough for somebody else', await page.locator('[data-field=password]').count(), 0);
  t.ok('and opens their own school', (await t.text(page, '#school')).includes('Two') && await page.locator('#search').count() === 1);
  await page.unrouteAll();
  await page.context().unrouteAll();
  const refreshToken = await page.evaluate(() => JSON.parse(sessionStorage.getItem('school-office')).refresh);
  await page.click('#sign-out');
  await page.waitForSelector('[data-field=password]');
  await t.quiet(page);
  const again = await fetch(`${world.URL}/api/auth/refresh`, { method: 'POST', headers: { 'X-Tenant': 'sample-two', 'Content-Type': 'application/json' }, body: JSON.stringify({ refreshToken }) });
  t.is('a sign-out ends the session at the server', [Boolean(refreshToken), again.status], [true, 401]);

  let code = null;
  await page.route('**/api/auth/login', route => route.fulfill({ json: { requiresMfa: true, mfaChallengeToken: 'sample' } }));
  await page.route('**/api/auth/mfa/verify', route => { code = route.request().postDataJSON().code; return route.fulfill({ status: 401, json: {} }); });
  await page.fill('[data-field=username]', 'cashier@sample-two.example');
  await page.fill('[data-field=password]', 'sample');
  await page.keyboard.press('Enter');
  await page.fill('[data-field=code]', '123 456');
  await page.keyboard.press('Enter');
  await t.quiet(page);
  t.is('a code typed with a space is sent without it', code, '123456');
}

async function tabLeftBehind(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await page.reload();
  await page.waitForSelector('#tabs a');
  await t.quiet(page);
  t.is('a reload at work goes on', await page.locator('#search').count(), 1);
  await page.evaluate(() => { const kept = JSON.parse(sessionStorage.getItem('school-office')); kept.used -= 6 * 60_000; sessionStorage.setItem('school-office', JSON.stringify(kept)); });
  await page.reload();
  await page.waitForSelector('#search, [data-field=password]');
  t.is('a tab opened again later asks for the password', await page.locator('[data-field=password]').count(), 1);
  t.is('and forgets the session', await page.evaluate(() => sessionStorage.length), 0);
  await fileLost(world, t, page);
}

// The page is made of many files, and none of it runs when one of them never arrives.
async function fileLost(world, t, page) {
  await page.route('**/js/screens/learner.js', route => route.abort());
  await page.goto(world.URL);
  t.is('it does not cry at once', await page.locator('#stuck').isVisible(), false);
  await page.waitForSelector('#stuck', { state: 'visible', timeout: 30_000 });
  t.ok('a page that cannot open says what to do', (await t.text(page, '#stuck')).includes('open the page again'));
  if (t.shots) await page.screenshot({ path: `${t.shots}/stuck-${t.width}.png` });
  await page.unroute('**/js/screens/learner.js');
  await page.click('#stuck button');
  await page.waitForSelector('[data-field=password]');
  t.is('and the note is gone when it opens', await page.locator('#stuck').count(), 0);
}

module.exports = { keepsWhatIsStored, rightChild, twoChildren, paidInParts, correctedBill, postedOnce, usedReceipt, steppedOnce, strangeDates, busyOffice, fewRequests, measuredWrong, anotherPerson, tabLeftBehind };
