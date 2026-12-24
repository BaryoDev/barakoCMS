// Two small sections of their own with one subject, so terms can be locked and learners moved in every run.
const KINDS = [['written-work', 20], ['performance-task', 50], ['summative-test-1', 30], ['summative-test-2', 30], ['term-examination', 50]];

async function twoClasses(world, t) {
  const api = await t.signInToApi('sample-one', 'registrar');
  const teacher = await t.signInToApi('sample-one', 'teacher');
  const cashier = await t.signInToApi('sample-one', 'cashier');
  const made = async (as, contentType, data) => {
    const answer = await as.ask('POST', '/api/contents', { contentType, data });
    t.is(`made ${contentType}`, answer.status, 200);
    return answer.body.id;
  };
  const year = (await api.get('/api/contents?contentType=school-year&filter[StartYear][eq]=2027')).items[0].id;
  const terms = (await api.get(`/api/contents?contentType=school-term&filter[SchoolYear][eq]=${year}`)).items.sort((a, b) => a.data.Number - b.data.Number).map(x => x.id);
  const Teacher = (await teacher.get('/api/me')).userId;
  const Subject = await made(api, 'subject', { Name: `Zampol ${world.run}`, Code: `z${world.run}` });
  const [one, two] = [{ Name: `Una ${world.run}` }, { Name: `Dalawa ${world.run}` }];
  for (const s of [one, two]) {
    s.id = await made(api, 'section', { Name: s.Name, GradeLevel: 7, SchoolYear: year });
    s.cls = await made(api, 'class', { Subject, Section: s.id, Teacher, TeacherName: 'Kunwari Guro', WeightGroup: 'academic' });
  }
  const learners = [];
  for (const name of ['Alpas', 'Bughaw', 'Kawayan']) {
    const learner = await made(api, 'learner', { LastName: `${name}${world.run}`, FirstName: 'Subok', Sex: 'male', BirthDate: '2015-03-04' });
    learners.push(await made(api, 'enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 7, Origin: 'new', Section: one.id }));
  }
  t.is('charged', (await cashier.ask('POST', '/api/schools/assessments', { schoolYear: 2027, gradeLevel: 7, on: '2027-06-10' })).status, 200);
  for (const id of learners) t.is('enrolled', (await api.ask('POST', `/api/schools/enrolments/${id}/steps`, { to: 'Enrolled', on: '2027-06-14', sectionId: one.id })).status, 200);
  const itemsOf = async (cls, term, day) => {
    const ids = [];
    for (const [i, [Component, HighestPossibleScore]] of KINDS.entries()) ids.push(await made(teacher, 'class-record-item', { Class: cls, Term: term, Title: `${i + 1} ${Component.replaceAll('-', ' ')}`, Component, HighestPossibleScore, GivenOn: day }));
    return ids;
  };
  await itemsOf(one.cls, terms[0], '2027-07-05');
  const second = await itemsOf(one.cls, terms[1], '2027-11-15');
  await itemsOf(two.cls, terms[0], '2027-07-05');
  await itemsOf(two.cls, terms[1], '2027-11-22');
  const move = async id => {
    const { data } = await api.get(`/api/contents/${id}`);
    t.is('moved', (await api.ask('PUT', `/api/contents/${id}`, { data: { ...data, Section: two.id } })).status, 200);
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
  await broughtAlong(o, t, school);
  await o.end();
  await decided(t, school);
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

async function broughtAlong(o, t, { teacher, one, two, terms, learners, second, move }) {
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
  await o.end();
}

module.exports = { grades };
