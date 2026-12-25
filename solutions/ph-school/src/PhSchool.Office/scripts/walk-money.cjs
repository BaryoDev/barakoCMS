// What families owe, the voucher money that does not add up, and fees that take long to charge.
const { hands, chargeOnly } = require('./hands.cjs');

const cents = pesos => Math.round(pesos * 100);
const UP_TO = '2027-12-01';

async function balances(world, t) {
  for (const role of ['cashier', 'principal', 'auditor']) {
    const o = await t.office(role);
    const { page } = o;
    const api = await t.signInToApi('sample-one', role);
    const said = (section = '', number = 1) => api.get(`/api/schools/balances?schoolYear=2027&asOf=${UP_TO}${section}&pageSize=100&page=${number}`);
    await o.tab('Balances');
    // What this page was told, since the other width posts payments meanwhile.
    const told = page.waitForResponse(r => r.url().includes('/schools/balances?') && r.url().includes(`asOf=${UP_TO}`) && r.ok());
    await page.fill('#as-of', UP_TO);
    const answer = await (await told).json();
    await t.quiet(page);
    t.ok('somebody owes something', answer.totalItems > 3 && answer.totals.overdue > 0);
    t.is(`${role}: who is on the list, in this order`, await page.locator('#balance-list tbody [data-account]').evaluateAll(all => all.map(b => b.dataset.account)), answer.items.map(i => i.learnerId));
    const all = [...answer.items];
    for (let n = 2; all.length < answer.totalItems; n++) all.push(...(await said('', n)).items);
    t.is('the totals are of all, to the centavo', cents(answer.totals.balance), all.reduce((sum, i) => sum + cents(i.amounts.balance), 0));
    t.is(`${role}: the totals above`, [await t.text(page, '#all-balance'), await t.text(page, '#all-overdue')], [t.peso(answer.totals.balance), t.peso(answer.totals.overdue)]);
    const row = await page.locator('#balance-totals td').allInnerTexts();
    const shown = n => n === 0 ? '' : t.peso(n);
    const a = answer.totals;
    t.is(`${role}: the totals below`, row.map(x => x.split('\n')[0]), [t.peso(a.charged), shown(a.less), shown(a.paid), t.peso(a.balance), ...[a.notDue, a.days1To30, a.days31To60, a.days61To90, a.over90Days].map(shown)]);
    t.ok('the steps are the choice of the school', (await t.text(page, '#about-ages')).includes('a choice of the school, and no rule of DepEd'));
    t.is('no word that shames, and no red', [/debt|delinquen|default|bad payer/i.test(await t.text(page, '#view')), await page.locator('#balances .red').count()], [false, 0]);
    await o.shot('balances');

    const names = await page.locator('#balance-list [data-account]').allInnerTexts();
    t.is('no name runs into the line under it', await page.locator('#balance-list th:has(small) .link').evaluateAll(all => all.filter(link => {
      const words = document.createRange();
      words.selectNodeContents(link);
      return words.getBoundingClientRect().bottom > link.parentElement.querySelector('small').getBoundingClientRect().top + 1;
    }).length), 0);
    t.is('no two learners look the same', names.filter((n, i) => names.indexOf(n) !== i), []);

    const first = answer.items[0];
    await t.press(page, `[data-account="${first.learnerId}"]`);
    await page.fill('#as-of', UP_TO);
    await t.quiet(page);
    t.is(`${role}: the account says the same`, [(await t.text(page, 'h2')).replace(/ \(record \w{4}\)$/, ''), await t.text(page, '#family-owes'), await t.text(page, '#overdue')], [first.displayName, t.peso(first.amounts.balance), t.peso(first.amounts.overdue)]);
    await page.goBack();
    await t.quiet(page);
    t.is('back is the list again, up to the same day', [await page.inputValue('#as-of'), await page.locator('#balance-list').count()], [UP_TO, 1]);
    const sections = await page.locator('#balance-section option').evaluateAll(all => all.map(x => [x.value, x.textContent]));
    const [id, name] = sections.find(([, text]) => text.includes('Sample Narra'));
    await page.selectOption('#balance-section', id);
    await t.quiet(page);
    const part = await said(`&section=${id}`);
    t.ok(`${role}: ${name} has accounts`, part.totalItems > 0);
    t.is(`${role}: one section`, [await page.locator('#balance-list tbody tr').count(), await t.text(page, '#all-balance')], [Math.min(part.totalItems, 100), t.peso(part.totals.balance)]);
    await o.end();
  }
  for (const role of ['registrar', 'teacher']) {
    const o = await t.office(role);
    t.is(`${role} has no balances`, await o.page.locator('#tabs >> text="Balances"').count(), 0);
    await o.end();
  }
  await longList(t);
}

// More accounts than one answer holds, a name with markup in it, and a payment that is posted while the list is read.
async function longList(t) {
  const o = await t.office('cashier');
  const { page } = o;
  let paid = 0;
  let answers = 0;
  const amounts = balance => ({ charged: 100, less: 0, paid: 100 - balance, balance, notDue: 0, days1To30: balance, days31To60: 0, days61To90: 0, over90Days: 0, overdue: balance, dueDateNotDecided: 0, credit: 0, fromEarlierYears: 0 });
  const items = Array.from({ length: 250 }, (_, i) => ({ learnerId: `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`, displayName: `Listahan${i}, Subok${i === 0 ? t.NASTY : ''}`, gradeLevel: 7, section: 'Sample', status: 'Enrolled', amounts: amounts(50) }));
  await page.route('**/api/schools/balances**', route => {
    const number = Number(new URL(route.request().url()).searchParams.get('page'));
    // Who paid goes to the end of the list, and everybody after them moves up by one.
    if (++answers === 3) { paid = 1; items.push(items.shift()); }
    return route.fulfill({ json: { schoolYear: '2027-2028', asOf: UP_TO, totals: amounts(50 * 250 - paid), items: items.slice((number - 1) * 100, number * 100), page: number, pageSize: 100, totalItems: 250 } });
  });
  await page.evaluate(() => { window.print = () => { document.body.dataset.printed = document.querySelectorAll('#balance-list tbody tr').length; }; });
  await o.tab('Balances');
  t.is('a hundred at first, and it says so', await t.text(page, '#balance-part'), '100 of 250 shown. The totals are of all.');
  t.ok('markup in a name is text', (await t.text(page, '#balance-list tbody th')).includes('<img onerror'));
  await t.press(page, '#more-balances');
  t.is('then two hundred', await page.locator('#balance-list tbody tr').count(), 200);
  await t.press(page, '#print');
  t.is('the paper has all of them once, though somebody paid in between', [await page.getAttribute('body', 'data-printed'), new Set(await page.locator('[data-account]').evaluateAll(all => all.map(b => b.dataset.account))).size], ['250', 250]);
  t.is('and the newer total', await t.text(page, '#all-balance'), t.peso(12499));
  await page.unroute('**/api/schools/balances**');
  await page.route('**/api/schools/balances**', route => route.fulfill({ status: 409, json: { errors: [{ name: 'generalErrors', reason: 'Ledger entry 5: A sample reason.' }] } }));
  await o.tab('Balances');
  t.ok('a broken account stops the list and says which', (await t.text(page, '#balances .message')).includes('A sample reason.'));
  t.is('and no total is shown', await page.locator('.figures').count(), 0);
  o.refusals++;
  await o.end();
}

// Bills on which the programme paid less, more, twice, and for somebody who is not on them.
async function voucherMoney(world, t) {
  const { api, made, year } = await hands(t);
  const cashier = await t.signInToApi('sample-one', 'cashier');
  const principal = await t.signInToApi('sample-one', 'principal');
  const section = await made(api, 'section', { Name: `Resibo ${world.run}`, GradeLevel: 7, SchoolYear: year });
  const names = ['Kulang', 'Sobra', 'Walang', 'Amihan', 'Dalampasigan', 'Himagsik', 'Lakambini', 'Ngiti', 'Paruparo', 'Tala', 'Yakal'].map(n => `${n}${world.run}`);
  const [enrolments, learners] = [[], []];
  for (const [i, LastName] of names.entries()) {
    learners.push(await made(api, 'learner', { LastName, FirstName: `Subok${'abcdefghijk'[i]}`, Sex: i % 2 ? 'male' : 'female', BirthDate: `2015-${String(i + 1).padStart(2, '0')}-0${1 + i % 9}`, MothersMaidenName: `Halimbawa${'abcdefghijk'[i]}` }));
    enrolments.push(await made(api, 'enrolment', { Learner: learners[i], SchoolYear: year, GradeLevel: 7, Origin: 'new', Section: section }));
    if (i !== 2) await made(api, 'subsidy-grant', { Enrolment: enrolments[i], Program: 'sample-voucher', CertificateNumber: `PERA-${i}-${world.run}`, Amount: 9000.25, Status: 'active' });
  }
  await chargeOnly(t, cashier, enrolments, 2027, 7);
  for (const id of enrolments) {
    t.is('enrolled', (await api.ask('POST', `/api/schools/enrolments/${id}/steps`, { to: 'Enrolled', on: '2027-06-14', sectionId: section })).status, 200);
  }
  const statement = await made(api, 'billing-statement', { SchoolYear: year, Program: 'sample-voucher', Number: `PERA-${world.run}`, BilledOn: '2027-08-02' });
  const line = (i, ReceivedAmount) => made(api, 'billing-line', { Statement: statement, Learner: learners[i], GradeLevel: 7, Amount: 9000.25, Status: 'paid', ReceivedAmount, ReceivedOn: '2027-09-06' });
  await line(0, 8000);
  await line(1, 9500.75);
  for (let i = 3; i < names.length; i++) await line(i, 9000.25);
  const pay = async (i, amount) => t.is('the programme paid', (await cashier.ask('POST', `/api/schools/enrolments/${enrolments[i]}/payments`, { amount, paidOn: '2027-09-06', receiptNumber: `PERA${i}-${world.run}`, method: 'cheque', program: 'sample-voucher' })).status, 200);
  await pay(0, 8000);
  await pay(1, 9500.75);
  await pay(2, 1234567.5);
  for (let i = 3; i < names.length; i++) await pay(i, 9000.25);

  const o = await t.office('principal');
  const { page } = o;
  await o.tab('Vouchers');
  await page.fill('#as-of', UP_TO);
  await t.quiet(page);
  const answer = await principal.get(`/api/schools/vouchers/check?schoolYear=2027&asOf=${UP_TO}`);
  t.is('every finding is there once', await page.locator('.finding').evaluateAll(all => all.map(f => f.dataset.code).sort()), answer.findings.map(f => f.code).sort());
  const money = page.locator('.group-of', { has: page.locator('h4:has-text("Money received from the programme")') });
  const [short, tooMuch, noClaim] = ['VCH-PAID-SHORT', 'VCH-PAID-TOO-MUCH', 'VCH-MONEY-WITHOUT-CLAIM'].map((code, i) => money.locator(`[data-code=${code}]`, { hasText: names[i] }));
  t.ok('paid short, in pesos', (await short.first().textContent()).includes('₱1,000.25'));
  t.ok('paid too much, in pesos', (await tooMuch.first().textContent()).includes('₱500.50'));
  t.ok('money without a claim, in pesos', (await noClaim.first().textContent()).includes('₱1,234,567.50'));
  t.is('no amount is written another way', /PHP \d/.test(await page.textContent('#check')), false);
  t.is('every kind of finding has a place', await page.locator('h4:text-is("Other")').count(), 0);
  const order = await page.locator('#check section').evaluateAll(all => all.map(s => s.dataset.severity));
  t.is('mistakes first, then what to look at, then notes', order, ['Error', 'Warning', 'Info'].filter(s => answer.findings.some(f => f.severity === s)));
  const table = await page.locator('#overview tbody tr').evaluateAll(rows => rows.map(r => [...r.querySelectorAll('td')].map(c => Number(c.textContent))));
  t.is('the table counts them all', [0, 1, 2].map(i => table.reduce((sum, r) => sum + r[i], 0)), [answer.errors, answer.warnings, answer.notes]);
  await o.shot('voucher-money');
  await page.click('[data-group=money] button');
  t.is('the table leads to the group', await page.evaluate(() => document.activeElement.textContent.includes('Money received')), true);
  const hidden = await page.locator('.folded .finding').count();
  t.ok('many of one kind are folded', hidden > 0);
  await page.emulateMedia({ media: 'print' });
  t.is('paper has them all', await page.locator('.finding:visible').count(), answer.findings.length);
  await page.emulateMedia({ media: null });
  const unfold = page.locator('button:has-text("more like this")');
  while (await unfold.count()) await unfold.first().click();
  t.is('and open', await page.locator('.finding:visible').count(), answer.findings.length);
  await short.first().locator('button:has-text("Open the account of")').click();
  await t.quiet(page);
  t.ok('a finding about money leads to the account', (await t.text(page, 'h2')).includes(names[0]));
  const programme = (await principal.all('voucher-programme')).find(p => p.data.Code === 'sample-voucher').data.Name;
  t.ok('the programme is called by its name', (await t.text(page, '.figures')).includes(`${programme} owes the school`));
  await o.end();
}

// Charging is one step for a whole grade level and can take long. Closing the page in the middle must not charge anybody twice.
async function slowCharging(world, t) {
  const { api, made, year } = await hands(t);
  const principal = await t.signInToApi('sample-one', 'principal');
  const cashier = await t.signInToApi('sample-one', 'cashier');
  const lost = t.width < 600;
  const level = lost ? 5 : 6;
  for (const [i, Amount] of [1000.05, 250.5].entries()) await made(principal, 'fee-schedule-line', { SchoolYear: year, GradeLevel: level, Code: `B${i}${world.run}`, Name: 'Sample fee', Amount, Category: 'other' });
  const enrolments = [];
  for (let i = 0; i < 12; i++) {
    const learner = await made(api, 'learner', { LastName: `Bagal${'abcdefghijkl'[i]}${world.run}`, FirstName: 'Subok', Sex: 'male', BirthDate: '2016-03-04' });
    enrolments.push(await made(api, 'enrolment', { Learner: learner, SchoolYear: year, GradeLevel: level, Origin: 'new' }));
  }
  const chargesOf = async () => Promise.all(enrolments.map(async id => (await cashier.get(`/api/contents?contentType=ledger-entry&filter[Enrolment][eq]=${id}&pageSize=100`)).items.map(i => i.data).filter(d => d.Kind === 'charge').map(d => d.Fee)));
  const ask = async o => {
    await o.tab('Charge fees');
    await o.page.selectOption('[data-field=gradeLevel]', String(level));
    await o.page.fill('[data-field=on]', '2027-06-10');
    await t.press(o.page, '#view form button[type=submit]');
  };

  const o = await t.office('cashier');
  await ask(o);
  t.is('nothing is charged by looking', (await chargesOf()).flat().length, 0);
  let sent = 0;
  let let_go;
  const held = new Promise(next => { let_go = next; });
  // One walk closes the page while the server is at it. In the other the server has done it, and only the answer is lost.
  let served;
  await o.page.route('**/api/schools/assessments', async route => { sent++; await held; if (lost) served = (await route.fetch()).status(); else await route.continue(); });
  await o.page.click('#charge');
  const working = await t.text(o.page, '#working');
  t.ok('it says that it works and must not be closed', working.includes('Keep this page open') && working.includes('Nobody is ever charged twice'));
  t.is('and nothing else can be pressed', await o.page.locator('#view form[inert], #preview[inert], .bar-below[inert]').count(), 3);
  await o.shot('charging');
  let asked = null;
  o.page.removeAllListeners('dialog');
  o.page.on('dialog', d => { asked = d.message(); return d.dismiss(); });
  await o.page.click('#tabs >> text="Payments"');
  t.ok('leaving asks first', asked?.includes('still being charged'));
  t.is('and staying stays', await o.page.locator('#working').count(), 1);
  let_go();
  if (lost) while (!served) await new Promise(next => setTimeout(next, 100));
  else await new Promise(next => setTimeout(next, 150));
  await o.page.context().close();
  t.is('it was sent once', sent, 1);

  let before;
  for (let calm = 0; calm < 3;) {
    const now = JSON.stringify(await chargesOf());
    calm = now === before ? calm + 1 : 0;
    before = now;
    await new Promise(next => setTimeout(next, 700));
  }
  const charged = JSON.parse(before).filter(fees => fees.length).length;
  console.log(`${t.width} closed in the middle: ${charged} of ${enrolments.length} charged`);
  t.ok('closed in the middle: all or nobody', charged === enrolments.length || (charged === 0 && !lost));

  const again = await t.office('cashier');
  await ask(again);
  if (charged) t.ok('who is charged is not in the list', (await t.text(again.page, '#nothing')).includes('already charged'));
  else {
    await t.press(again.page, '#charge');
    await t.saved(again.page);
    t.is('nothing is left to ask about', await again.page.locator('#working').count(), 0);
  }
  const after = await chargesOf();
  t.ok('everybody has every fee once', after.every(fees => fees.length >= 2 && new Set(fees).size === fees.length));
  await again.end();
}

// The list of the year: the counts of the server, a hundred at a time, and two children with one name.
async function enrolmentList(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  // What the page itself was told, since the other walk enrols learners meanwhile.
  const answerTo = async (which, act) => { const [got] = await Promise.all([page.waitForResponse(a => a.url().includes('/api/schools/enrolments?') && a.url().includes(which)), act()]); return got.json(); };
  const year = await answerTo('page=1&pageSize=1', () => o.tab('Enrolment'));
  const said = await answerTo('status=Enrolled', () => t.press(page, '[data-show=Enrolled]'));
  t.ok('somebody is enrolled', said.totalItems > 0);
  t.is('the counts are those of the server', await page.locator('[data-show]').evaluateAll(all => all.map(b => [b.dataset.show, Number(b.textContent.split(': ')[1])])), said.counts.filter(c => c.count).map(c => [c.status, c.count]));
  t.is('and so are the learners', await page.locator('#enrolments tbody tr').count(), said.items.length);
  t.is('and the seats', await page.locator('#seats tbody tr').evaluateAll(all => all.map(r => Number(r.querySelector('td').textContent))), year.sections.map(s => s.enrolled));
  await o.shot('enrolment-list');
  const born = said.items.filter(i => i.displayName.startsWith('Halimbawa'));
  const items = Array.from({ length: 130 }, (_, i) => ({ enrolmentId: `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`, learnerId: born[i % 2].learnerId, displayName: i < 2 ? `Iisa${t.NASTY}` : `Iba${i}`, gradeLevel: 7, sectionId: null, section: null, status: 'Enrolled' }));
  await page.route('**/api/schools/enrolments?**', route => {
    const number = Number(new URL(route.request().url()).searchParams.get('page'));
    return route.fulfill({ json: { ...said, items: items.slice((number - 1) * 100, number * 100), totalItems: 130 } });
  });
  await t.press(page, '[data-show=Enrolled]');
  t.is('a hundred at first', await page.locator('#enrolments tbody tr').count(), 100);
  const twins = (await page.locator('#enrolments tbody th').allInnerTexts()).slice(0, 2);
  t.ok('two with one name are told apart by the birth date', twins[0] !== twins[1] && twins.every(n => n.includes('<img') && n.includes('born')));
  await t.press(page, '#more-enrolments');
  t.is('then all', await page.locator('#enrolments tbody tr').count(), 130);
  await o.end();
}

module.exports = { enrolmentList, balances, voucherMoney, slowCharging };
