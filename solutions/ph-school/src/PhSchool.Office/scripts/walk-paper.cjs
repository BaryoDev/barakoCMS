const path = require('node:path');
const { hands } = require('./hands.cjs');

// The two sizes a school office has in its printer, and what the margins of app.css leave of them in CSS pixels, upright and lying.
const PAPERS = [['a4', '210mm', '297mm', 703, 1032], ['long', '8.5in', '13in', 725, 1157]];
const LEARNERS = 45;
const letters = n => [...String(n).padStart(2, '0')].map(d => 'abcdefghij'[d]).join('');

// A full section with nine subjects, long names, ten items and an account with many entries, so that everything needs a second page.
async function fullSection(world, t) {
  const h = await hands(t);
  const { api, teacher, made, year, terms, Teacher, enrol } = h;
  const section = await made(api, 'section', { Name: `Papel ${world.run}`, GradeLevel: 7, SchoolYear: year, Capacity: 50 });
  const classes = [];
  for (const [i, name] of ['Araling Halimbawa', 'Edukasyon sa Sample at Pangkabuhayan', 'Filipino', 'Ingles', 'Matematika', 'Musika, Sining at Sample', 'Pagpapakatao', 'Agham', 'Karagdagan'].entries()) {
    classes.push(await made(api, 'class', { Subject: await made(api, 'subject', { Name: `${name} ${world.run}`, Code: `p${i}${world.run}` }), Section: section, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' }));
  }
  const learners = await enrol(section, 7, Array.from({ length: LEARNERS }, (_, i) => `Papel-Mahabang Apelyido ${letters(i)}${world.run}`));
  const kinds = [['written-work', 20], ['performance-task', 50], ['summative-test-1', 30], ['summative-test-2', 30], ['term-examination', 50], ...Array(5).fill(['written-work', 25])];
  for (const [i, [Component, HighestPossibleScore]] of kinds.entries()) {
    const item = await made(teacher, 'class-record-item', { Class: classes[0], Term: terms[0], Title: `Sample item ${i + 1}`, Component, HighestPossibleScore, GivenOn: '2027-07-05' });
    t.is('scores', (await teacher.ask('PUT', `/api/schools/classes/${classes[0]}/scores`, { scores: learners.map((id, n) => ({ itemId: item, enrolmentId: id, points: (n * 7 + i) % 20, was: null })) })).status, 200);
  }
  const cashier = await t.signInToApi('sample-one', 'cashier');
  for (let i = 0; i < 30; i++) t.is('paid', (await cashier.ask('POST', `/api/schools/enrolments/${learners[0]}/payments`, { amount: 100 + i, paidOn: `2027-07-${String(i + 1).padStart(2, '0')}`, receiptNumber: `P${i}-${world.run}`, method: 'cash', description: 'Sample payment' })).status, 200);
  return { ...h, section, classes, learners, name: `Papel-Mahabang Apelyido aa${world.run}` };
}

// What a person holding the paper needs: nothing cut off at the edge, whose it is on every page, and every name.
async function onPaper(o, t, name, { names = [], says = [] }) {
  const { page } = o;
  const before = page.viewportSize();
  await page.emulateMedia({ media: 'print' });
  const ready = () => page.evaluate(() => { dispatchEvent(new Event('beforeprint')); return document.documentElement.classList.contains('broad'); });
  const lying = await ready();
  for (const [paper, width, height, upright, across] of PAPERS) {
    await page.setViewportSize({ width: lying ? across : upright, height: 1000 });
    await ready();
    const cut = await page.evaluate(() => [...document.querySelectorAll('#view *')].filter(e => {
      const box = e.getBoundingClientRect();
      return e.checkVisibility() && box.width && !e.children.length && (box.right > innerWidth + 1 || box.left < -1 || e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).overflow !== 'visible');
    }).map(e => e.outerHTML.slice(0, 120)));
    t.is(`${name} on ${paper}: nothing is cut off`, cut.slice(0, 3), []);
    if (o.shots) await page.pdf({ path: path.join(o.shots, `${o.role}-${name}-${paper}.pdf`), width, height, landscape: lying });
  }
  await ready();
  const seen = await page.evaluate(() => document.body.innerText);
  const bare = await page.evaluate(() => [...document.querySelectorAll('#view table')].filter(t => t.rows.length > 13 && !t.tHead.querySelector('.again')?.checkVisibility()).map(t => t.id));
  t.is(`${name}: long tables that do not say on each page whose they are`, bare, []);
  t.ok(`${name} names the school`, seen.includes('Sample School One'));
  t.is(`${name} is printed on white`, await page.evaluate(() => getComputedStyle(document.body).backgroundColor), 'rgb(255, 255, 255)');
  t.is(`${name}: every name is on it`, names.filter(n => !seen.includes(n)), []);
  for (const what of says) t.ok(`${name} says "${what}"`, seen.includes(what));
  await page.evaluate(() => dispatchEvent(new Event('afterprint')));
  await page.emulateMedia({ media: null });
  t.is(`${name}: left on the screen afterwards`, await page.locator('.again').count(), 0);
  await page.setViewportSize(before);
}

async function paper(world, t) {
  // One width is enough, since paper has its own.
  if (t.width < 600) return;
  const school = await fullSection(world, t);
  const names = Array.from({ length: LEARNERS }, (_, i) => `Papel-Mahabang Apelyido ${letters(i)}${world.run}`);
  const o = await t.office('teacher');
  await o.tab('Classes');
  await t.press(o.page, `[data-class="${school.classes[0]}"]`);
  await t.press(o.page, '[data-term="1"]');
  await onPaper(o, t, 'scores', { names, says: ['First term', 'Sample item 10', `Papel ${world.run}`] });
  await t.press(o.page, '[data-part=grades]');
  await onPaper(o, t, 'term-grades', { names, says: ['first term', 'Araling Halimbawa'] });
  await t.press(o.page, '[data-part=people]');
  await onPaper(o, t, 'class-list', { names, says: ['Araling Halimbawa'] });
  await o.end();

  const r = await t.office('registrar');
  await r.tab('Report cards');
  await r.page.selectOption('#card-section', school.section);
  await t.quiet(r.page);
  await onPaper(r, t, 'section-sheet', { names, says: ['First term', `Papel ${world.run}`, 'Karagdagan'] });
  await r.page.evaluate(() => dispatchEvent(new Event('beforeprint')));
  t.is('each page of the section sheet says', await r.page.evaluate(() => document.querySelector('.again').textContent), `Report cards, All grades of a section, 2027-2028, Grades of a section, Grade 7 Papel ${world.run}, First term`);
  await r.page.evaluate(() => dispatchEvent(new Event('afterprint')));
  await t.press(r.page, `[data-card="${school.learners[0]}"]`);
  await onPaper(r, t, 'card', { names: names.slice(0, 1), says: ['Karagdagan', 'This is not the report card'] });
  await r.tab('Vouchers');
  await r.page.fill('#as-of', '2027-12-01');
  await t.quiet(r.page);
  await onPaper(r, t, 'voucher-check', { says: ['Checked', 'As of'] });
  await r.end();

  const p = await t.office('principal');
  await p.tab('Report cards');
  await t.press(p.page, '[data-part=awards]');
  await p.page.selectOption('#award-level', '7');
  await t.quiet(p.page);
  await onPaper(p, t, 'awards', { names, says: ['Grade 7', 'Not decided yet'] });
  await p.end();

  const c = await t.office('cashier');
  await c.page.fill('#search', names[0]);
  await t.press(c.page, '#learners button');
  await onPaper(c, t, 'statement', { names: names.slice(0, 1), says: ['The family owes', `P29-${world.run}`] });
  await c.tab('Balances');
  await c.page.fill('#as-of', '2027-12-01');
  await t.quiet(c.page);
  await c.page.selectOption('#balance-section', school.section);
  await t.quiet(c.page);
  await onPaper(c, t, 'balances', { names, says: ['What families owe', 'All 45 learners', `Papel ${world.run}`, 'no rule of DepEd'] });
  await c.tab('Vouchers');
  await t.press(c.page, '[data-part=owed]');
  await c.page.fill('#as-of', '2027-12-01');
  await t.quiet(c.page);
  await onPaper(c, t, 'money-received', { says: ['Still owed to the school', 'Up to'] });
  await c.end();
}

module.exports = { paper };
