// A section of its own whose adviser is the teacher: one learner with all grades, one with the same, one who fails and one without grades.
const { hands, schoolOfToday } = require('./hands.cjs');

const KINDS = [['written-work', 20], ['performance-task', 50], ['summative-test-1', 30], ['summative-test-2', 30], ['term-examination', 50]];
const DAYS = ['2026-07-06', '2026-11-16', '2027-02-08'];
const SHARES = [0.95, 0.95, 0.3];

async function gradedSection(world, t) {
  const at = await schoolOfToday(world, t, 'kard');
  const { api, teacher, made, year, terms, Teacher, enrol } = await hands(t, at, 2026);
  const principal = await t.signInToApi(at, 'principal');
  await made(principal, 'fee-schedule-line', { SchoolYear: year, GradeLevel: 8, Code: `K${world.run}`, Name: 'Sample fee', Amount: 100, Category: 'other' });
  const section = await made(api, 'section', { Name: `Walo ${world.run}`, GradeLevel: 8, SchoolYear: year, Adviser: Teacher, AdviserName: 'Kunwari Guro' });
  const area = `Zampol ${world.run}`;
  const subject = await made(api, 'subject', { Name: area, Code: `k${world.run}` });
  const cls = await made(api, 'class', { Subject: subject, Section: section, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' });
  const learners = await enrol(section, 8, ['Amihan', 'Bayani', 'Cayetano', 'Dalisay'].map(name => `${name}${world.run}`));
  const exams = [];
  for (const [i, term] of terms.entries()) for (const [k, [Component, HighestPossibleScore]] of KINDS.entries()) {
    const Item = await made(teacher, 'class-record-item', { Class: cls, Term: term, Title: `${i}${k} sample`, Component, HighestPossibleScore, GivenOn: DAYS[i] });
    if (Component === 'term-examination') exams.push(Item);
    const steps = SHARES.map((share, l) => ({ op: 'create', id: crypto.randomUUID(), contentType: 'score', data: { Item, Class: cls, Enrolment: learners[l], Points: Math.floor(HighestPossibleScore * share) - i } }));
    const answer = await teacher.ask('POST', '/api/contents/batch', { steps });
    if (answer.status !== 200) throw new Error(JSON.stringify(answer));
  }
  const next = await made(api, 'section', { Name: `Walo B ${world.run}`, GradeLevel: 8, SchoolYear: year });
  const nextClass = await made(api, 'class', { Subject: subject, Section: next, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' });
  return { at, api, principal, teacher, terms, next, nextClass, section, area, cls, learners, exam: exams[0], name: `Walo ${world.run}` };
}

async function cards(world, t) {
  const school = await gradedSection(world, t);
  await stillOpen(t, school);
  await lockTerms(school);
  await adviser(t, school);
  await clearing(t, school);
  await issuing(t, school);
  await deciding(t, school);
  await remedial(t, school);
  await others(t, school);
  await afterTheLock(t, school);
}

const openSection = async (o, t, section) => {
  await o.tab('Report cards');
  await o.page.selectOption('#card-section', section);
  await t.quiet(o.page);
};
const openCard = async (o, t, { section, learners }, i, term) => {
  await openSection(o, t, section);
  await t.press(o.page, `[data-card="${learners[i]}"]`);
  if (term) await t.press(o.page, `#view [data-term="${term}"]`);
};
const cellsOf = (page, selector) => page.locator(`${selector} tbody tr`).evaluateAll(rows => rows.map(r => [...r.children].map(c => { const list = [...c.querySelectorAll('li')]; return list.length ? list.map(l => l.textContent).join('\n') : c.innerText.trim(); })));
const printedRows = card => card.rows.map(r => [[r.area.trim(), r.descriptor].filter(Boolean).join('\n'), ...r.terms, [r.final, r.remark].filter(Boolean).join('\n')]);
const draftOf = async (as, enrolment, term) => (await as.get(`/api/schools/enrolments/${enrolment}/report-card?throughTerm=${term}`));

const step = async (as, { cls, terms }, i, what, body) => {
  const answer = await as.ask('POST', `/api/schools/classes/${cls}/terms/${terms[i]}/${what}`, body ?? {});
  if (answer.status >= 300) throw new Error(JSON.stringify(answer));
};
const lockTerms = async school => { for (const i of [0, 1, 2]) await step(school.teacher, school, i, 'lock'); };

async function stillOpen(t, school) {
  const o = await t.office('teacher', school.at);
  await openCard(o, t, school, 0, 1);
  const draft = await draftOf(school.teacher, school.learners[0], 1);
  t.is('a term that is not locked is not on the card', draft.card.rows[0].terms[0], '');
  t.is('so the card shows none', await cellsOf(o.page, '#card-rows'), printedRows(draft.card));
  t.ok('and staff see which class is not locked', (await t.text(o.page, '#for-staff')).includes(`Term 1 is not locked for ${school.area}`));
  await o.end();
}

async function adviser(t, school) {
  const { teacher, section, area, learners } = school;
  const o = await t.office('teacher', school.at);
  const { page } = o;
  await openSection(o, t, section);
  t.is('an adviser finds the grades and no awards', [await page.locator('[data-part=awards]').count(), await page.locator('#section-sheet').count()], [0, 1]);
  const answer = await teacher.get(`/api/schools/sections/${section}/grades`);
  t.is('four learners', answer.learners.length, 4);
  const first = l => l.grades.find(g => g.term === 1);
  t.ok('some have a grade and one has none', first(answer.learners[0]).grade && first(answer.learners[3]).grade === null);
  t.is('the grades of the first term', await page.locator('#section-sheet tbody td').allInnerTexts(), answer.learners.map(l => String(first(l).grade ?? 'None yet')));
  await t.press(page, '#view [data-term="3"]');
  const third = l => String(l.grades.find(g => g.term === 3).grade ?? 'None yet');
  t.ok('the third term is not the first', third(answer.learners[0]) !== String(first(answer.learners[0]).grade));
  t.is('the grades of the third term', await page.locator('#section-sheet tbody td').allInnerTexts(), answer.learners.map(third));
  await t.press(page, '#view [data-term="1"]');
  await page.click('#why-missing summary');
  t.ok('and why one is missing', (await t.text(page, '#why-missing')).includes(first(answer.learners[3]).reasons[0]));
  await o.shot('section-grades');
  await t.press(page, '#view [data-term=year]');
  t.is('the end of the year', (await cellsOf(page, '#section-sheet')).map(r => [r[1].split('\n')[0], r[2]]), answer.learners.map(l => [String(l.yearEnd.finals[0].grade ?? 'None yet'), String(l.yearEnd.generalAverage ?? 'None yet')]));
  t.is('who did not pass', await page.locator('#section-sheet td small').allInnerTexts(), answer.learners.filter(l => l.yearEnd.finals[0].passed === false).map(() => 'Not passed'));
  await o.shot('section-year');
  await t.press(page, `[data-card="${learners[0]}"]`);
  const draft = await draftOf(teacher, learners[0], 1);
  t.is('what the card prints', await cellsOf(page, '#card-rows'), printedRows(draft.card));
  t.ok('with the grade of the learning area', draft.card.rows[0].area.trim() === area && draft.card.rows[0].terms[0]);
  t.is('what staff look at first', await page.locator('#for-staff li').allInnerTexts(), draft.forStaff);
  await t.press(page, '#view [data-term="3"]');
  t.is('a term called "Term 1" is not called "the term 1"', await page.locator('[aria-label="Report card through"] button').allInnerTexts(), ['Through term 1', 'Through term 2', 'Through term 3']);
  t.is('an adviser gives no card out and decides nothing', await page.locator('#issue, #given-out, #decisions, #list-remedial-mark, [data-file]').count(), 0);
  await o.shot('card');
  await t.press(page, '#back');
  t.is('back is the section', await page.inputValue('#card-section'), section);
  await o.end();
}

async function clearing(t, school) {
  const { principal, name, learners } = school;
  const awards = () => principal.get('/api/schools/awards?schoolYear=2026&gradeLevel=8');
  const mine = list => list.filter(x => learners.includes((x.learner ?? x).enrolmentId));
  t.is('no award is decided before the clearance', mine((await awards()).awardees).length, 0);
  const o = await t.office('principal', school.at);
  const { page } = o;
  await o.tab('Report cards');
  await t.press(page, '[data-part=awards]');
  await page.selectOption('#award-level', '8');
  await t.quiet(page);
  for (const [i, answer] of [[0, 'no'], [1, 'yes'], [2, 'no']]) await page.click(`[data-clearance="${learners[i]}"] [data-answer=${answer}]`);
  t.is('three answers wait', await t.text(page, '#save-clearance'), 'Save 3 answers');
  await t.press(page, '#save-clearance');
  await t.saved(page);
  const now = await awards();
  t.is('the server has them', (await principal.all('award-clearance')).filter(c => learners.includes(c.data.Enrolment)).map(c => [learners.indexOf(c.data.Enrolment), c.data.HasDerogatoryRecord]).sort(), [[0, false], [1, true], [2, false]]);
  t.is('each learner is in one list', [mine(now.awardees).length, mine(now.notDecided).length, mine(now.notQualified).length], [1, 1, 2]);
  const inList = async id => await page.locator(`#${id}`).count() ? (await cellsOf(page, `#${id}`)).filter(r => r[0].includes(name)) : [];
  const line = l => `${l.displayName}\n${l.section}`;
  const plain = rows => rows.map(([who, why]) => [who.replace(/\n+/g, '\n'), why.replace(/\n+/g, '\n')]);
  t.is('who gets the award', (await inList('awardees')).map(r => r[0].replace(/\n+/g, '\n')), mine(now.awardees).map(line));
  t.is('who is not decided, and why', plain(await inList('not-decided')), mine(now.notDecided).map(r => [line(r.learner), r.reasons.join('\n')]));
  t.is('who does not get it, and why', plain(await inList('not-qualified')), mine(now.notQualified).map(r => [line(r.learner), r.reasons.join('\n')]));
  t.is('the counts', await t.text(page, '#award-counts'), `${now.learners} learners looked at: ${now.awardees.length} award${now.awardees.length === 1 ? '' : 's'}, ${now.notDecided.length} not decided yet, ${now.notQualified.length} without.`);
  t.is('one line for each learning area', await page.locator('#area-awards tbody tr').count(), now.learningAreas.length);
  await o.shot('awards');
  await o.end();
}

async function issuing(t, school) {
  const { api, teacher, principal, exam, cls, section, learners } = school;
  const o = await t.office('registrar', school.at);
  const { page } = o;
  await openCard(o, t, { section, learners }, 0);
  t.ok('nothing is given out yet', (await t.text(page, '#given-out')).includes('None yet'));
  await t.press(page, '#issue');
  await o.field('comment', 'Sample comment, well done');
  t.is('what is empty is listed before it goes out', await page.locator('#blanks li').allInnerTexts(), ['Attendance of term 1']);
  await o.shot('give-out');
  const issued = async () => (await api.get(`/api/schools/enrolments/${learners[0]}/report-cards`)).issued;
  t.is('nothing is given out by asking', (await issued()).length, 0);
  await t.press(page, '#card-work button[type=submit]');
  await t.saved(page);
  const [card] = await issued();
  t.is('the server kept it', [card.version, card.throughTerm, card.card.comment], [1, 1, 'Sample comment, well done']);
  t.ok('it is on the list, and the same as the records', /Through term 1, version 1[^]*The records still say the same/.test(await t.text(page, `[data-issue="${card.id}"]`)));
  const [download] = await Promise.all([page.waitForEvent('download'), page.click(`[data-file="${card.id}"]`)]);
  t.is('the file has no name of a child', download.suggestedFilename(), 'report-card-term-1-version-1.xlsx');
  const bytes = require('node:fs').readFileSync(await download.path());
  t.is('and is a workbook', bytes.subarray(0, 2).toString(), 'PK');
  await t.saved(page);

  await step(principal, school, 0, 'reopening', { reason: 'Sample reason, a wrong score' });
  const score = (await teacher.get(`/api/contents?contentType=score&filter[Class][eq]=${cls}&filter[Enrolment][eq]=${learners[0]}&pageSize=100`)).items.find(s => s.data.Item === exam);
  t.is('a score is put right later', (await teacher.ask('PUT', `/api/contents/${score.id}`, { data: { ...score.data, Points: 5 } })).status, 200);
  await step(teacher, school, 0, 'lock');
  await openCard(o, t, { section, learners }, 0);
  const [{ differences }] = await issued();
  t.ok('the records differ now', differences.length > 0);
  t.is('each difference is shown', await cellsOf(page, `[data-differences="${card.id}"]`), differences.map(d => [d.where, d.was || 'Empty', d.now || 'Empty']));
  await t.press(page, '#issue');
  await t.press(page, '#card-work button[type=submit]');
  await t.saved(page);
  t.is('the new one is version 2 and the old one stays', await page.locator('[data-issue]').evaluateAll(all => all.map(x => /version \d/.exec(x.innerText)[0])), ['version 2', 'version 1']);
  t.is('the server has two', (await issued()).map(i => i.version), [2, 1]);
  t.ok('and says which it replaces', /Replaces version 1 of \d+ \w+ 20\d\d/.test(await page.locator('[data-issue]').first().innerText()));
  await o.shot('given-out');
  await o.end();
}

async function deciding(t, school) {
  const { principal, section, learners } = school;
  const o = await t.office('principal', school.at);
  const { page } = o;
  await openCard(o, t, { section, learners }, 2);
  t.is('no decision before the last term', await page.locator('#decisions').count(), 0);
  await t.press(page, '#view [data-term="3"]');
  await t.press(page, '[data-decision=absences]');
  await o.shot('decision');
  await o.field('DecidedOn', '2026-12-01');
  await t.press(page, '#decisions .panel button[type=submit]');
  t.ok('the decision and the reason are needed', /Credit is still given is needed[^]*Reason is needed/.test(await t.text(page, '#decisions .panel')));
  await o.field('Exempted', { label: 'Yes' });
  await o.field('Reason', 'Sample reason, a long illness');
  await t.press(page, '#decisions .panel button[type=submit]');
  o.refusals = 1;
  t.ok('what the rules ask for is told by the server, and nothing typed is lost', (await page.locator('[data-field=Exempted]').evaluate(b => b.parentNode.querySelector('.error').innerText)).includes('needs the document') && await page.locator('[data-field=Reason]').inputValue() === 'Sample reason, a long illness');
  await o.shot('decision-refused');
  await o.field('Document', 'Sample certificate, folder 3');
  await t.press(page, '#decisions .panel button[type=submit]');
  await t.saved(page);
  const held = async () => (await principal.get(`/api/contents?contentType=head-decision&filter[Enrolment][eq]=${learners[2]}`)).items.map(i => [i.data.About, i.data.Exempted, i.data.Reason, i.data.Cancelled ?? false]);
  t.is('the server has the decision', await held(), [['absences', true, 'Sample reason, a long illness', false]]);
  t.ok('and the page shows it', /Credit is still given[^]*Sample reason/.test(await t.text(page, '#decided')));
  await t.press(page, '#decided >> text="Cancel it"');
  await t.press(page, '#decisions .panel button[type=submit]');
  await t.saved(page);
  t.is('cancelled, it stays on record', await held(), [['absences', true, 'Sample reason, a long illness', true]]);
  t.ok('and is not in use', (await t.text(page, '#decided')).includes('None recorded'));
  await t.press(page, '[data-decision=absences]');
  await o.field('Exempted', { label: 'No' });
  await o.field('Reason', 'Sample reason, no letter');
  await t.press(page, '#decisions .panel button[type=submit]');
  await t.saved(page);
  t.is('the same entry is used again', await held(), [['absences', false, 'Sample reason, no letter', false]]);
  await o.shot('decided');
  await o.end();
}

async function remedial(t, school) {
  const { api, principal, section, area, learners } = school;
  const o = await t.office('registrar', school.at);
  const { page } = o;
  await openCard(o, t, { section, learners }, 3, 3);
  await t.press(page, '#issue');
  t.is('every empty place of a card without grades', await page.locator('#blanks li').allInnerTexts(), [...[1, 2, 3].map(n => `${area}: Term ${n}`), `${area}: Final grade`, 'General average', 'Remark', ...[1, 2, 3].map(n => `Attendance of term ${n}`)]);
  await openCard(o, t, { section, learners }, 2, 3);
  t.ok('a registrar reads the decision and changes none', (await t.text(page, '#decided')).includes('no letter') && await page.locator('#decided button, [data-decision]').count() === 0);
  t.is('the remark is blank while a decision is not used', (await draftOf(api, learners[2], 3)).card.remark, '');
  t.ok('and staff read why', (await t.text(page, '#for-staff')).includes('The remark is blank until then.'));
  const [decision] = (await principal.get(`/api/contents?contentType=head-decision&filter[Enrolment][eq]=${learners[2]}`)).items;
  t.is('without the decision', (await principal.ask('PUT', `/api/contents/${decision.id}`, { data: { ...decision.data, Cancelled: true } })).status, 200);
  await openCard(o, t, { section, learners }, 2, 3);
  const before = (await draftOf(api, learners[2], 3)).card;
  await t.press(page, '[data-add=remedial-mark]');
  await o.field('Subject', { label: area });
  await o.field('Mark', '90');
  await o.field('CompletedOn', '2026-12-01');
  await o.shot('remedial');
  await t.press(page, '#list-remedial-mark .panel button[type=submit]');
  await t.saved(page);
  const after = (await draftOf(api, learners[2], 3)).card;
  t.ok('the mark changes the card', before.remark !== after.remark && (await t.text(page, '#card')).includes(after.remark));
  t.is('and the card shown is the new one', await cellsOf(page, '#card-rows'), printedRows(after));
  t.ok('the mark is in the list', (await t.text(page, '#table-remedial-mark')).includes('90'));
  await openCard(o, t, { section, learners }, 0, 3);
  await t.press(page, '[data-add=remedial-mark]');
  await o.field('Subject', { label: area });
  await o.field('Mark', '90');
  await o.field('CompletedOn', '2026-12-01');
  await t.press(page, '#list-remedial-mark .panel button[type=submit]');
  o.refusals = 1;
  t.ok('an area that was passed gets none, and the box says why', (await page.locator('[data-field=Subject]').evaluate(b => b.parentNode.querySelector('.error').innerText)).includes('passed'));
  await o.end();
}

// The learner brings a locked grade along, and then the old section opens the term again.
async function afterTheLock(t, school) {
  const { api, principal, teacher, learners, next, nextClass, terms } = school;
  const { data } = await api.get(`/api/contents/${learners[1]}`);
  t.is('moved', (await api.ask('PUT', `/api/contents/${learners[1]}`, { data: { ...data, Section: next, MovedOn: '2026-09-21' } })).status, 200);
  await step(teacher, { cls: nextClass, terms }, 0, 'lock');
  await step(principal, school, 0, 'reopening', { reason: 'Sample reason' });
  const o = await t.office('principal', school.at);
  const { page } = o;
  await openSection(o, t, next);
  const grade = (await principal.get(`/api/schools/sections/${next}/grades`)).learners[0].grades.find(g => g.term === 1);
  t.ok('the locked grade stays, and the server says what changed', grade.grade && grade.changedAfterLock);
  await t.press(page, '#view [data-term="1"]');
  t.is('the section shows both', [await page.locator('#section-sheet tbody td').first().innerText(), (await page.locator('#after-lock li').allInnerTexts()).map(x => x.endsWith(grade.changedAfterLock))], [`${grade.grade}\nChanged since`, [true]]);
  await o.shot('after-lock');
  await t.press(page, `[data-card="${learners[1]}"]`);
  t.ok('and so does the card, for staff only', (await t.text(page, '#for-staff')).includes(grade.changedAfterLock) && !(await t.text(page, '#card')).includes(grade.changedAfterLock));
  await o.tab('Classes');
  await t.press(page, `[data-class="${nextClass}"]`);
  await t.press(page, '#view [data-part=grades]');
  await t.press(page, '#view [data-term="1"]');
  t.is('and the class', await page.locator('[data-after-lock]').allInnerTexts(), [grade.changedAfterLock]);
  await o.shot('after-lock-class');
  await o.end();
}

async function others(t, school) {
  const { section, learners } = school;
  const o = await t.office('auditor', school.at);
  const { page } = o;
  await openCard(o, t, { section, learners }, 0, 3);
  t.is('an auditor reads the cards given out, and changes nothing', [await page.locator('[data-issue]').count(), await page.locator('#issue, [data-add], [data-decision]').count()], [2, 0]);
  await o.shot('card');
  await o.end();
  const p = await t.office('cashier', school.at);
  t.is('a cashier has no report cards', await p.page.locator('#tabs >> text="Report cards"').count(), 0);
  await p.end();
}

module.exports = { cards };
