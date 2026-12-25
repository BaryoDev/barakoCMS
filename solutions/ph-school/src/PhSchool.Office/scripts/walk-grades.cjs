const { hands } = require('./hands.cjs');

// Two small sections of their own with one subject, so terms can be locked and learners moved in every run.
const KINDS = [['written-work', 20], ['performance-task', 50], ['summative-test-1', 30], ['summative-test-2', 30], ['term-examination', 50]];

async function twoClasses(world, t) {
  const { api, teacher, made, year, terms, Teacher, enrol } = await hands(t);
  const Subject = await made(api, 'subject', { Name: `Zampol ${world.run}`, Code: `z${world.run}` });
  const [one, two] = [{ Name: `Una ${world.run}` }, { Name: `Dalawa ${world.run}` }];
  for (const s of [one, two]) {
    s.id = await made(api, 'section', { Name: s.Name, GradeLevel: 7, SchoolYear: year });
    s.cls = await made(api, 'class', { Subject, Section: s.id, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' });
  }
  one.other = await made(api, 'class', { Subject: await made(api, 'subject', { Name: `Sining ${world.run}`, Code: `y${world.run}` }), Section: one.id, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' });
  const learners = await enrol(one.id, 7, ['Alpas', 'Bughaw', 'Kawayan'].map(name => `${name}${world.run}`));
  const itemsOf = async (cls, term, day, firstDay = day) => {
    const ids = [];
    for (const [i, [Component, HighestPossibleScore]] of KINDS.entries()) ids.push(await made(teacher, 'class-record-item', { Class: cls, Term: term, Title: `${i + 1} ${Component.replaceAll('-', ' ')}`, Component, HighestPossibleScore, GivenOn: i ? day : firstDay }));
    return ids;
  };
  await itemsOf(one.cls, terms[0], '2027-07-05');
  const second = await itemsOf(one.cls, terms[1], '2027-11-15', '2027-09-21');
  await itemsOf(two.cls, terms[0], '2027-07-05');
  await itemsOf(two.cls, terms[1], '2027-11-22');
  const move = async id => {
    const { data } = await api.get(`/api/contents/${id}`);
    t.is('moved', (await api.ask('PUT', `/api/contents/${id}`, { data: { ...data, Section: two.id, MovedOn: '2027-09-24' } })).status, 200);
  };
  return { api, teacher, terms, one, two, learners, second, move };
}

const sheetOf = async (as, cls, term) => new Map((await as.get(`/api/schools/classes/${cls}/grades?termId=${term}`)).learners.map(l => [l.enrolmentId, l.grades[0]]));
const shown = (page, id) => page.locator(`[data-grade="${id}"]`).innerText();
const openClass = async (o, t, cls, part) => { await o.tab('Classes'); await t.press(o.page, `[data-class="${cls}"]`); await o.page.waitForSelector('[data-part=scores]'); if (part) await t.press(o.page, `[data-part=${part}]`); };

async function grades(world, t) {
  const school = await twoClasses(world, t);
  const o = await t.office('teacher');
  await gradesOfATerm(o, t, school);
  await lockedByTeacher(o, t, school);
  await openedAgain(t, school);
  await broughtAlong(world, o, t, school);
  await o.end();
  await decided(t, school);
  await excused(world, t, school);
  await fromAnotherSchool(world, t, school);
}

async function gradesOfATerm(o, t, { teacher, one, terms, learners }) {
  const { page } = o;
  await openClass(o, t, one.cls);
  await t.press(page, '[data-term="1"]');
  const box = (r, c) => page.locator(`#scores input[data-c="${c}"]`).nth(r);
  for (const [r, scores] of [[18, 45, 27, 24, 40], [10, 20, 11, 9, 13], [15]].entries()) for (const [c, n] of scores.entries()) await box(r, c).fill(String(n));
  const asked = o.log.urls.length;
  await t.press(page, '#save-scores');
  await t.saved(page);
  t.is('eleven scores go in one request', o.log.urls.length - asked, 1);
  await t.press(page, '[data-part=grades]');
  const sheet = await sheetOf(teacher, one.cls, terms[0]);
  t.is('two grades given and one held', learners.map(id => sheet.get(id).state), ['Given', 'Given', 'Held']);
  for (const id of learners) t.is('the grade shown is the one the server gives', await shown(page, id), String(sheet.get(id).grade ?? 'None yet'));
  t.is('what a held grade waits for', await page.locator(`[data-reasons="${learners[2]}"] li`).allInnerTexts(), sheet.get(learners[2]).reasons);
  t.ok('rules that are not confirmed are counted', /^Not confirmed yet: \d+ rules? behind these grades/.test(await t.text(page, '#not-confirmed summary')));
  await page.click('#not-confirmed summary');
  await page.click(`[data-steps="${learners[0]}"] summary`);
  const { steps } = sheet.get(learners[0]);
  const told = await t.text(page, `[data-steps="${learners[0]}"] table`);
  t.ok('every part of the steps is there', steps.components.length === 3 && steps.components.every(c => told.includes(`${c.percentage}%`) && told.includes(String(c.weightedScore)) && c.parts.every(p => told.includes(p.name))));
  t.ok('and what they add up to', new RegExp(`Added together\\s+${steps.initialGrade}`).test(told));
  const size = page.viewportSize();
  if (t.width < 600) await page.setViewportSize({ width: 320, height: size.height });
  t.is('no word is broken in the middle, on the smallest phone either', await page.locator(`[data-steps="${learners[0]}"] tbody th`).evaluateAll(all => all.flatMap(th => [...th.textContent.matchAll(/[\p{L}]+/gu)].filter(word => {
    const range = document.createRange();
    range.setStart(th.firstChild, word.index);
    range.setEnd(th.firstChild, word.index + word[0].length);
    return new Set([...range.getClientRects()].map(r => r.top)).size !== 1;
  }).map(word => word[0]))), []);
  t.ok('and the page itself does not scroll sideways', await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.setViewportSize(size);
  t.is('each number stands under its name', await page.locator(`[data-steps="${learners[0]}"] tbody tr`).nth(2).locator('td').last().evaluate(td => { const at = td.closest('table').querySelector('thead th:last-child').getBoundingClientRect(); return Math.abs(td.getBoundingClientRect().right - at.right) < 1; }), true);
  await o.shot('term-grades');

  await t.press(page, '[data-part=scores]');
  await box(0, 0).fill('');
  await t.press(page, '#save-scores');
  await page.waitForSelector('#outcome .panel');
  await o.shot('take-back-a-score');
  await t.press(page, '#outcome button[type=submit]');
  t.ok('a reason is needed', (await t.text(page, '#outcome')).includes('Why is needed'));
  await o.field('reason', 'Sample: typed for the wrong learner');
  await t.press(page, '#outcome button[type=submit]');
  await t.saved(page);
  const mine = async () => (await teacher.get(`/api/contents?contentType=score&filter[Class][eq]=${one.cls}&filter[Enrolment][eq]=${learners[0]}&pageSize=100`)).items.map(i => i.data).filter(d => d.Cleared || d.Points === 17);
  t.is('the score is taken back and stays on record', (await mine()).map(d => [d.Points, d.ClearReason]), [[18, 'Sample: typed for the wrong learner']]);
  await t.press(page, '[data-part=grades]');
  t.is('the grade waits for it', await shown(page, learners[0]), 'None yet');
  await openClass(o, t, one.cls);
  await t.press(page, '[data-term="1"]');
  t.is('the box is empty when the class is opened again', await box(0, 0).inputValue(), '');
  await box(0, 0).fill('17');
  await t.press(page, '#save-scores');
  await t.saved(page);
  t.is('and a score can be typed again', (await mine()).map(d => [d.Points, d.Cleared ?? false]), [[17, false]]);
}

async function lockedByTeacher(o, t, { teacher, one, terms }) {
  const { page } = o;
  await t.press(page, '[data-part=grades]');
  await t.press(page, '#lock');
  t.ok('who has no grade yet is told before locking', /1 learner of 3 has no grade yet[^]*Kawayan/.test(await t.text(page, '#missing')));
  await o.shot('lock');
  t.is('nothing is locked by asking', (await teacher.get(`/api/schools/classes/${one.cls}/grades?termId=${terms[0]}`)).terms[0].locked, false);
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);
  t.ok('locked, and how many are without a grade', (await t.text(page, '.done')).includes('1 learner has no grade in it'));
  t.is('the server has it locked', (await teacher.get(`/api/schools/classes/${one.cls}/grades?termId=${terms[0]}`)).terms[0].locked, true);
  t.is('a teacher cannot open it again', await page.locator('#reopen, #lock').count(), 0);
  await t.press(page, '[data-part=scores]');
  t.is('no box to type in', [await page.locator('#scores input').count(), await page.locator('#locked').count()], [0, 1]);
  await t.press(page, '[data-term="2"]');
  t.ok('the next term is open', await page.locator('#scores input').count());
}

async function openedAgain(t, { teacher, one, terms }) {
  const o = await t.office('principal');
  const { page } = o;
  await openClass(o, t, one.cls, 'grades');
  await t.press(page, '[data-term="1"]');
  await t.press(page, '#reopen');
  await o.field('reason', 'Sample: one score was missing');
  await o.shot('reopen');
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);
  const state = (await teacher.get(`/api/schools/classes/${one.cls}/grades?termId=${terms[0]}`)).terms[0];
  t.is('open again with the reason', [state.locked, state.reason], [false, 'Sample: one score was missing']);
  t.ok('the reason and who are shown', /Opened again on .* by principal: Sample: one score was missing/.test(await t.text(page, '.lock')));
  await t.press(page, '#lock');
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);

  await o.tab('School set-up');
  await t.press(page, '#list-grading-policy button');
  t.ok('the open questions of the order can be answered', await page.locator('[data-field=HalfRounding]').count());
  await o.shot('grading-rules');
  await page.click('#list-grading-policy button:text("Cancel")');
  await t.press(page, '[data-part=sections]');
  await t.press(page, '[data-add=section]');
  const people = await page.locator('[data-field=Adviser] option').allInnerTexts();
  t.ok('teachers come first', people[1].includes('Teacher'));
  await o.field('Adviser', { index: 1 });
  t.is('the printed name is filled in', await page.inputValue('[data-field=AdviserName]'), people[1].split(',')[0]);
  await page.fill('[data-field=AdviserName]', 'Kunwari Guro');
  await o.field('Adviser', { index: 2 });
  t.is('a name that was typed stays', await page.inputValue('[data-field=AdviserName]'), 'Kunwari Guro');
  await page.click('.panel button:text("Cancel")');
  await o.end();
}

async function broughtAlong(world, o, t, { teacher, one, two, terms, learners, second, move }) {
  const { page } = o;
  t.is('a score in the open term', (await teacher.ask('PUT', `/api/schools/classes/${one.cls}/scores`, { scores: [{ itemId: second[0], enrolmentId: learners[1], points: 12, was: null }] })).status, 200);
  await move(learners[0]);
  await move(learners[1]);
  await o.tab('Classes');
  await openClass(o, t, two.cls, 'grades');
  await t.press(page, '[data-term="1"]');
  const sheet = await sheetOf(teacher, two.cls, terms[0]);
  t.ok('the grade came along', sheet.get(learners[0]).broughtFrom && sheet.get(learners[0]).grade);
  t.is('and is shown', await shown(page, learners[0]), String(sheet.get(learners[0]).grade));
  t.ok('with where it is from', (await t.text(page, '#term-grades')).includes(`Brought from ${one.Name}, the section before`));
  await o.shot('brought-along');
  await t.press(page, '[data-part=scores]');
  t.is('no scores are typed for it', [await page.locator('#scores input').count(), await page.locator('#scores >> text="Came with a grade"').count()], [0, 2]);
  await openClass(o, t, one.cls, 'people');
  await t.press(page, '[data-part=scores]');
  await t.press(page, '[data-term="2"]');
  const typedOf = await page.locator('#scores input').evaluateAll(all => all.map(b => [b.getAttribute('aria-label').split(',')[0], b.value]));
  t.is('what was given before the move can still be corrected here', [typedOf.filter(([name]) => name.startsWith('Bughaw')), typedOf.filter(([name]) => name.startsWith('Kawayan')).length], [[[`Bughaw${world.run}`, '12']], 5]);
  await page.locator(`#scores input[aria-label^="Bughaw${world.run}"]`).fill('13');
  await t.press(page, '#save-scores');
  await t.saved(page);
  t.is('and the server has it', (await teacher.get(`/api/contents?contentType=score&filter[Item][eq]=${second[0]}`)).items.map(i => i.data.Points), [13]);
  await t.press(page, '[data-part=people]');
  t.is('the old class still names them', await page.locator('#class-list td:has-text("In another section now")').count(), 2);
}

async function decided(t, { teacher, one, two, terms, learners }) {
  const o = await t.office('principal');
  const { page } = o;
  await openClass(o, t, two.cls, 'grades');
  await t.press(page, '[data-term="2"]');
  t.is('one learner waits for a decision', await page.locator('[data-decide]').count(), 1);
  await t.press(page, `[data-decide="${learners[1]}"]`);
  await o.field('choice', { label: `Only the scores of ${one.Name}` });
  await o.field('reason', 'Sample reason');
  await o.shot('decide');
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);
  t.is('the server has the decision', (await sheetOf(teacher, two.cls, terms[1])).get(learners[1]).decision, { choice: 'earlier-section', reason: 'Sample reason' });
  t.ok('and the page tells it', (await t.text(page, '#term-grades')).includes('The principal decided: only the scores of the section before count. Sample reason'));
  await t.press(page, `[data-decide="${learners[1]}"]`);
  t.ok('the reason until now is shown', (await t.text(page, '#grade-work')).includes('The reason until now: Sample reason'));
  t.is('and the choice until now', await page.locator('[data-field=choice] option:checked').innerText(), `Only the scores of ${one.Name}`);
  await o.field('choice', { label: 'The scores of both sections together' });
  await o.field('reason', 'Sample: the teachers agreed');
  await o.shot('change-decision');
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);
  t.is('the server has the new decision', (await sheetOf(teacher, two.cls, terms[1])).get(learners[1]).decision, { choice: 'both-sections', reason: 'Sample: the teachers agreed' });
  await o.end();
}

async function excused(world, t, { teacher, one, terms, learners, second }) {
  const last = learners[2];
  t.is('a score of who stays', (await teacher.ask('PUT', `/api/schools/classes/${one.cls}/scores`, { scores: [{ itemId: second[0], enrolmentId: last, points: 9, was: null }] })).status, 200);
  const o = await t.office('principal');
  const { page } = o;
  const names = second.map((id, i) => `${i + 1} ${KINDS[i][0].replaceAll('-', ' ')}`);
  const excuse = async (item, reason) => {
    await t.press(page, '#excuse');
    await o.field('Enrolment', { value: last });
    await o.field('Item', { label: names[item] });
    await o.field('Reason', reason);
    await t.press(page, '.panel button[type=submit]');
  };
  const entries = async () => (await teacher.get(`/api/contents?contentType=score-excuse&filter[Class][eq]=${one.cls}`)).items.map(i => [i.data.Item, i.data.Reason, i.data.Cancelled ?? false]);
  await openClass(o, t, one.cls);
  await t.press(page, '[data-term="2"]');
  t.is('a principal types no score', await page.locator('#scores input').count(), 0);
  t.is('only who is in the section can be excused', await t.press(page, '#excuse').then(() => page.locator('[data-field=Enrolment] option').count()), 1);
  await page.click('.panel button:text("Cancel")');
  await excuse(0, 'Sample reason');
  t.ok('who has a score cannot be excused', (await t.text(page, '.panel .message')).includes('This learner already has a score for it.'));
  t.is('and the reason stays typed', await page.inputValue('[data-field=Reason]'), 'Sample reason');
  await page.click('.panel button:text("Cancel")');
  await excuse(1, 'Sample: in hospital that week');
  await t.saved(page);
  o.refusals++;
  t.is('the server has the excuse', await entries(), [[second[1], 'Sample: in hospital that week', false]]);
  t.is('the sheet says it', await page.locator('#scores td.excused').count(), 1);
  t.ok('with why, and who approved it', /Kawayan[^]*2 performance task[^]*in hospital[^]*principal/.test(await t.text(page, '#excused')));
  await o.shot('excused');

  const mine = await t.office('teacher');
  await openClass(mine, t, one.cls);
  await t.press(mine.page, '[data-term="2"]');
  t.is('the teacher has no box where a learner is excused', [await mine.page.locator('#scores input').count(), await mine.page.locator('#scores td.excused').count(), await mine.page.locator('#excuse').count()], [6, 1, 0]);
  await mine.end();

  await t.press(page, '#excused button');
  await t.press(page, '.panel button[type=submit]');
  await t.saved(page);
  t.is('a cancelled excuse stays on record', await entries(), [[second[1], 'Sample: in hospital that week', true]]);
  t.is('and is not in the sheet', await page.locator('#scores td.excused, #excused').count(), 0 + await page.locator('p#excused').count());
  await excuse(1, 'Sample: a second paper came in');
  await t.saved(page);
  t.is('and can be made again', await entries(), [[second[1], 'Sample: a second paper came in', false]]);
  await o.end();
}

async function fromAnotherSchool(world, t, { api, one, terms, learners }) {
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', `Kawayan${world.run}`);
  await t.press(page, '#learners button');
  const has = async () => (await api.get(`/api/contents?contentType=outside-grade&filter[Enrolment][eq]=${learners[2]}`)).items.map(i => [i.data.Class, i.data.Grade, i.data.School, i.data.Cancelled ?? false]);
  await t.press(page, '#enter-card');
  await o.field('Term', { value: terms[1] });
  await o.field('School', 'Kunwari School of Nowhere');
  await o.field('Evidence', 'Sample report card');
  await t.press(page, '#outside-grades button[type=submit]');
  t.ok('a card without a grade is told', (await t.text(page, '#outside-grades form')).includes('Type at least one grade.'));
  await o.field(one.cls, '91');
  await o.field(one.other, '88');
  await o.shot('report-card');
  await t.press(page, '#outside-grades button[type=submit]');
  await page.waitForSelector('#outside-grades [aria-invalid=true]');
  o.refusals += 2;
  t.ok('a term with scores refuses it, at its own box', (await page.locator('#outside-grades p.error:visible').innerText()).includes('already has scores in this class and term'));
  t.ok('and the other one is saved', (await t.text(page, '#outside-grades .message')).includes('1 grade saved, 1 not'));
  t.is('as the server says', await has(), [[one.other, 88, 'Kunwari School of Nowhere', false]]);
  await o.shot('report-card-refused');
  await o.field(one.cls, '');
  await t.press(page, '#outside-grades button[type=submit]');
  await t.saved(page);
  t.is('pressing again adds nothing twice', (await has()).length, 1);
  await page.click('#outside button:text("Change")');
  await t.quiet(page);
  await o.field('Given', '89');
  await t.press(page, '#outside-grades button[type=submit]');
  await t.saved(page);
  t.is('a wrong grade is corrected', (await has())[0][1], 89);
  t.ok('and shown', /Sining[^]*Second term[^]*89[^]*Nowhere/i.test(await t.text(page, '#outside')));
  const grade = (await sheetOf(api, one.other, terms[1])).get(learners[2]);
  t.is('it counts as the other school gave it', [grade.grade, grade.fromSchool], [89, 'Kunwari School of Nowhere']);
  await o.shot('from-another-school');
  await page.click('#outside button:text("Cancel it")');
  await t.quiet(page);
  await t.press(page, '#outside-grades button[type=submit]');
  await t.saved(page);
  t.is('cancelled, and still on record', (await has())[0][3], true);
  await lisCheck(o, t, api, one);
  await o.end();
}

async function lisCheck(o, t, api, one) {
  const { page } = o;
  await o.tab('Official forms');
  await t.press(page, '[data-part=lis]');
  t.is('nothing is checked before a section is chosen', await page.locator('#lis').innerText(), '');
  await page.selectOption('#lis-section', one.id);
  await t.quiet(page);
  const said = await api.get(`/api/schools/lis/check?sectionId=${one.id}&page=1&pageSize=50`);
  t.ok('there is something to say', said.items.length > 0);
  t.is('the counts are those of the server', await t.text(page, '#lis-counts'), `${said.learners} learner${said.learners === 1 ? '' : 's'} looked at: ${said.errors} mistake${said.errors === 1 ? '' : 's'} and ${said.warnings} warning${said.warnings === 1 ? '' : 's'}.`);
  t.is('and so is every finding', await page.locator('.finding li').evaluateAll(all => all.map(f => f.dataset.code)), said.items.map(f => f.code));
  t.ok('with what to do, and the note', (await t.text(page, '#lis')).includes(said.items[0].action) && (await t.text(page, '#lis')).includes(said.note));
  await o.shot('lis');
  await t.press(page, '.finding button:text("Open the learner")');
  t.ok('it opens the learner', (await t.text(page, '#learner-name')).includes('Kawayan'));
  await t.press(page, '#first-day');
  await o.field('FirstAttendance', '2027-06-21');
  await t.press(page, '#this-year .panel button[type=submit]');
  await t.saved(page);
  t.ok('the first day present is put right there', /First day present\s+21 Jun 2027/.test(await t.text(page, '#this-year .facts')));
  await page.goBack();
  await t.quiet(page);
  t.is('and back is the list again, without that one', [await page.inputValue('#lis-section'), await page.locator('.finding li').count()], [one.id, said.items.length - 1]);
  await page.selectOption('#lis-section', 'school');
  await t.quiet(page);
  const whole = await api.get('/api/schools/lis/check?schoolYear=2027&page=1&pageSize=50');
  t.is('the whole school', await page.locator('.finding li').count(), whole.items.length);
}

async function ratings(world, t) {
  const { api, teacher, made, year, terms, Teacher, enrol } = await hands(t);
  const principal = await t.signInToApi('sample-one', 'principal');
  await made(principal, 'fee-schedule-line', { SchoolYear: year, GradeLevel: 1, Code: `R${world.run}`, Name: 'Sample fee', Amount: 100, Category: 'other' });
  const section = await made(api, 'section', { Name: `Isa ${world.run}`, GradeLevel: 1, SchoolYear: year });
  const cls = await made(api, 'class', { Subject: await made(api, 'subject', { Name: `Wika ${world.run}`, Code: `w${world.run}` }), Section: section, Teacher, TeacherName: 'Kunwari Guro' });
  const learners = await enrol(section, 1, ['Dilaw', 'Pula'].map(name => `${name}${world.run}`));
  // The server alone knows the codes, and its refusal names them.
  const asked = await teacher.ask('POST', '/api/contents', { contentType: 'learning-rating', data: { Class: cls, Term: terms[0], Enrolment: learners[0], Code: 'none' } });
  const codes = /not one of (.+)\.$/.exec(asked.body.errors.map(e => e.reason).find(r => r.includes('not one of')))[1].split(', ');
  t.ok('there are codes to choose from', codes.length > 1);
  const has = async type => (await teacher.get(`/api/contents?contentType=${type}&filter[Class][eq]=${cls}`)).items.map(i => [learners.indexOf(i.data.Enrolment), i.data.Code, i.data.Narrative ?? '']).sort((a, b) => a[0] - b[0]);

  const o = await t.office('teacher');
  const { page } = o;
  await o.tab('Classes');
  await t.press(page, `[data-class="${cls}"]`);
  await page.waitForSelector('#ratings');
  t.is('ratings stand in the place of scores', await page.locator('[data-part]').evaluateAll(all => all.map(b => b.dataset.part)), ['ratings', 'grades', 'people']);
  await t.press(page, '[data-term="1"]');
  const line = i => page.locator(`[data-enrolment="${learners[i]}"]`);
  const fill = async (i, code, words) => { await line(i).locator('[data-rating=code]').selectOption(code); if (words !== undefined) await line(i).locator('textarea').fill(words); };
  t.is('the ratings to choose are those of the server', await line(0).locator('[data-rating=code] option').allInnerTexts(), ['None yet', ...(await teacher.get(`/api/schools/classes/${cls}/grades?termId=${terms[0]}`)).ratings.map(r => `${r.code}, ${r.words}`)]);
  await fill(0, codes[0], 'Sample: reads short words aloud');
  await fill(1, codes[1]);
  t.is('no rating for the year in the first term', await page.locator('[data-rating=end]').count(), 0);
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('the server has both', await has('learning-rating'), [[0, codes[0], 'Sample: reads short words aloud'], [1, codes[1], '']]);
  await o.shot('ratings');
  await fill(0, codes[1], '');
  await line(1).locator('textarea').fill('Sample words');
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('both are changed, and emptied words are gone', await has('learning-rating'), [[0, codes[1], ''], [1, codes[1], 'Sample words']]);
  const other = (await teacher.get(`/api/contents?contentType=learning-rating&filter[Class][eq]=${cls}&filter[Enrolment][eq]=${learners[0]}`)).items[0];
  t.is('a colleague changes one', (await teacher.ask('PUT', `/api/contents/${other.id}`, { data: { ...other.data, Code: codes[0] } })).status, 200);
  await fill(0, codes.at(-1), 'Sample other words');
  await t.press(page, '#save-ratings');
  t.ok('it is told and not written over', (await t.text(page, '#outcome')).includes(`Somebody else saved ${codes[0]} here`));
  t.is('and stays', (await has('learning-rating'))[0][1], codes[0]);
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('a second press replaces it', (await has('learning-rating'))[0][1], codes.at(-1));

  const byColleague = async Code => t.is('a colleague changes it again', (await teacher.ask('PUT', `/api/contents/${other.id}`, { data: { ...(await teacher.get(`/api/contents/${other.id}`)).data, Code } })).status, 200);
  await byColleague(codes[0]);
  await fill(0, '');
  await t.press(page, '#save-ratings');
  await o.field('reason', 'Sample reason');
  await t.press(page, '#outcome button[type=submit]');
  t.ok('what somebody else saved is told and not taken back', (await t.text(page, '#outcome')).includes(`Somebody else saved ${codes[0]}`));
  t.is('and it stands', [(await teacher.get(`/api/contents/${other.id}`)).data.Code, (await teacher.get(`/api/contents/${other.id}`)).data.Cleared ?? false], [codes[0], false]);
  await byColleague(codes.at(-1));
  await t.press(page, '[data-term="2"]');
  await t.press(page, '[data-term="1"]');

  await fill(0, '');
  await t.press(page, '#save-ratings');
  await page.waitForSelector('#outcome .panel');
  await o.shot('take-back-a-rating');
  t.is('nothing is taken back by asking', (await has('learning-rating'))[0][1], codes.at(-1));
  await o.field('reason', 'Sample: meant for the next learner');
  await t.press(page, '#outcome button[type=submit]');
  await t.saved(page);
  const first = async () => (await teacher.get(`/api/contents/${other.id}`)).data;
  t.is('the rating is taken back and stays on record', [(await first()).Code, (await first()).Cleared, (await first()).ClearReason], [codes.at(-1), true, 'Sample: meant for the next learner']);
  t.is('the boxes are empty', [await line(0).locator('[data-rating=code]').inputValue(), await line(0).locator('textarea').inputValue()], ['', '']);
  await fill(0, codes.at(-1));
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('and it can be given again', [(await first()).Code, (await first()).Cleared ?? false], [codes.at(-1), false]);

  await t.press(page, '[data-term="3"]');
  const end = line(0).locator('[data-rating=end]');
  await end.selectOption(codes[0]);
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('the rating for the whole year', await has('year-end-rating'), [[0, codes[0], '']]);
  await t.press(page, '[data-term="2"]');
  await t.press(page, '[data-term="3"]');
  t.is('it is in its own box when the term is opened again', [await end.inputValue(), await line(0).locator('[data-rating=code]').inputValue()], [codes[0], '']);
  await end.selectOption(codes[1]);
  await t.press(page, '#save-ratings');
  await t.saved(page);
  t.is('and is changed there', await has('year-end-rating'), [[0, codes[1], '']]);
  await t.press(page, '[data-part=grades]');
  await t.press(page, '[data-term="1"]');
  t.is('the ratings of the term', await page.locator('[data-grade]').allInnerTexts(), [codes.at(-1), codes[1]]);
  await o.shot('term-ratings');
  await t.press(page, '#lock');
  t.ok('nobody is missing', (await t.text(page, '#missing')).includes('All 2 learners'));
  await t.press(page, '#grade-work button[type=submit]');
  await t.saved(page);
  await t.press(page, '[data-part=ratings]');
  t.is('locked, there is no box', [await page.locator('#ratings input, #ratings select, #ratings textarea').count(), await page.locator('#locked').count()], [0, 1]);
  const school = { api, teacher, made, year, terms, Teacher, section, cls, learners, codes };
  await ratedElsewhere(world, t, o, school);
  await ratedAndMoved(world, t, o, school);
  await o.end();
}

const openClassOf = async (o, t, cls) => { await o.tab('Classes'); await t.press(o.page, `[data-class="${cls}"]`); await t.quiet(o.page); };
const ratingsIn = async (o, t, cls, term) => { await o.tab('Classes'); await t.press(o.page, `[data-class="${cls}"]`); await o.page.waitForSelector('#ratings'); await t.press(o.page, `[data-term="${term}"]`); };

async function ratedElsewhere(world, t, mine, { api, terms, cls, learners, codes }) {
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', `Dilaw${world.run}`);
  await t.press(page, '#learners button');
  await t.press(page, '#enter-card');
  t.is('a rating is chosen in the place of a number', (await page.locator(`[data-field="${cls}"] option`).evaluateAll(all => all.map(x => x.value))).filter(Boolean), codes);
  await o.field('Term', { value: terms[1] });
  await o.field('School', 'Kunwari School of Nowhere');
  await o.field('Evidence', 'Sample report card');
  await o.field(cls, { value: codes[1] });
  await t.press(page, '#outside-grades button[type=submit]');
  await t.saved(page);
  const has = async () => (await api.get(`/api/contents?contentType=outside-grade&filter[Enrolment][eq]=${learners[0]}`)).items.map(i => [i.data.Code, i.data.Grade ?? null, i.data.Cancelled ?? false]);
  t.is('the server has the rating and no number', await has(), [[codes[1], null, false]]);
  await page.click('#outside button:text("Change")');
  await t.quiet(page);
  await o.field('Given', { value: codes[0] });
  await t.press(page, '#outside-grades button[type=submit]');
  await t.saved(page);
  t.is('a wrong rating is corrected', await has(), [[codes[0], null, false]]);
  await o.shot('rating-from-another-school');
  await o.end();
  await ratingsIn(mine, t, cls, 2);
  const line = mine.page.locator(`[data-enrolment="${learners[0]}"]`);
  t.ok('the teacher sees it', (await line.innerText()).includes(`Came with a rating: ${codes[0]}, `));
  t.is('and rates nothing over it', await line.locator('select, textarea').count(), 0);
}

async function ratedAndMoved(world, t, o, { api, teacher, made, year, terms, Teacher, section, cls, learners, codes }) {
  const { page } = o;
  const line = page.locator(`[data-enrolment="${learners[1]}"]`);
  await line.locator('[data-rating=code]').selectOption(codes[1]);
  await t.press(page, '#save-ratings');
  await t.saved(page);
  const there = (await api.get(`/api/contents/${cls}`)).data;
  const next = await made(api, 'section', { Name: `Dalawa ${world.run}`, GradeLevel: 1, SchoolYear: year });
  const nextClass = await made(api, 'class', { Subject: there.Subject, Section: next, Teacher, TeacherName: 'Kunwari Guro' });
  const { data } = await api.get(`/api/contents/${learners[1]}`);
  const lastDay = (await api.get(`/api/contents/${terms[1]}`)).data.EndsOn;
  t.is('moved on the last day of the second term', (await api.ask('PUT', `/api/contents/${learners[1]}`, { data: { ...data, Section: next, MovedOn: lastDay } })).status, 200);

  await page.reload();
  await ratingsIn(o, t, cls, 3);
  t.is('no rating here for a term after the move', await line.locator('select').count(), 0);
  await t.press(page, '[data-term="2"]');
  await line.locator('[data-rating=code]').selectOption(codes[0]);
  await t.press(page, '#save-ratings');
  await t.saved(page);

  const p = await t.office('principal');
  await openClassOf(p, t, nextClass);
  await t.press(p.page, '[data-part=grades]');
  await t.press(p.page, '[data-term="2"]');
  t.is('the decision is about ratings', await p.page.locator(`[data-decide="${learners[1]}"]`).innerText(), 'Decide which ratings count');
  await t.press(p.page, `[data-decide="${learners[1]}"]`);
  t.is('two ratings are never put together', (await p.page.locator('[data-field=choice] option').allInnerTexts()).slice(1), ['Only the ratings of this section', `Only the ratings of Isa ${world.run}`]);
  await p.field('choice', { index: 2 });
  await p.field('reason', 'Sample reason');
  await p.shot('decide-ratings');
  await t.press(p.page, '#grade-work button[type=submit]');
  await t.saved(p.page);
  t.is('the corrected rating counts in the new section', [await shown(p.page, learners[1]), (await sheetOf(teacher, nextClass, terms[1])).get(learners[1]).rating.code], [codes[0], codes[0]]);
  await p.end();
}

module.exports = { grades, ratings };
