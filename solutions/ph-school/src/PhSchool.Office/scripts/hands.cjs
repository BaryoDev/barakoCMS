// Charges these enrolments and nobody else, since the walk of the other width has learners in the same grade level.
async function chargeOnly(t, cashier, enrolments, schoolYear, gradeLevel) {
  const ask = { schoolYear, gradeLevel, on: `${schoolYear}-06-10` };
  const preview = (await cashier.ask('POST', '/api/schools/assessments', { ...ask, dryRun: true })).body.assessed.map(a => a.enrolmentId);
  const answer = await cashier.ask('POST', '/api/schools/assessments', { ...ask, leaveOut: preview.filter(id => !enrolments.includes(id)) });
  // Already done when the other width pressed Charge in between.
  const charged = [...(answer.body.assessed ?? []).map(a => a.enrolmentId), ...(answer.body.alreadyDone ?? [])];
  t.is('charged', [answer.status, enrolments.filter(id => !charged.includes(id))], [200, []]);
}

// Who does the set-up of a part, and a way to add an entry that must work.
async function hands(t, school = 'sample-one', starts = 2027) {
  const api = await t.signInToApi(school, 'registrar');
  const teacher = await t.signInToApi(school, 'teacher');
  const cashier = await t.signInToApi(school, 'cashier');
  const made = async (as, contentType, data) => {
    const answer = await as.ask('POST', '/api/contents', { contentType, data });
    t.is(`made ${contentType}`, answer.status, 200);
    return answer.body.id;
  };
  const year = (await api.get(`/api/contents?contentType=school-year&filter[StartYear][eq]=${starts}`)).items[0].id;
  const Teacher = (await teacher.get('/api/me')).userId;
  const enrol = async (section, level, names) => {
    const learners = [];
    for (const LastName of names) {
      const learner = await made(api, 'learner', { LastName, FirstName: 'Subok', Sex: 'male', BirthDate: `${starts - 12}-03-04` });
      learners.push(await made(api, 'enrolment', { Learner: learner, SchoolYear: year, GradeLevel: level, Origin: 'new', Section: section }));
    }
    await chargeOnly(t, cashier, learners, starts, level);
    for (const id of learners) t.is('enrolled', (await api.ask('POST', `/api/schools/enrolments/${id}/steps`, { to: 'Enrolled', on: `${starts}-06-14`, sectionId: section })).status, 200);
    return learners;
  };
  const terms = (await api.get(`/api/contents?contentType=school-term&filter[SchoolYear][eq]=${year}`)).items.sort((a, b) => a.data.Number - b.data.Number).map(x => x.id);
  return { api, teacher, made, year, terms, Teacher, enrol };
}

// A school of its own in the year of today, for what may not be dated in a year that has not begun.
async function schoolOfToday(world, t, called) {
  const school = `${called}-${world.run}`;
  const boss = { name: 'admin', password: require('node:fs').readFileSync(process.env.PHSCHOOL_ADMIN_PASSWORD_FILE, 'utf8').trim() };
  const must = async (as, where, body) => {
    const answer = await as.ask('POST', where, body);
    t.is(`${where} works`, answer.status < 300, true);
    return answer.body;
  };
  await must(await t.signInToApi('sample-one', 'admin', boss), '/api/tenants', { handle: school, name: 'Kunwari School (made up)' });
  const admin = await t.signInToApi(school, 'admin', boss);
  await must(admin, '/api/schools/setup', {});
  const roles = (await admin.get('/api/tenants/members/roles?pageSize=100')).items.filter(r => r.id.startsWith('7b1f0c10'));
  for (const role of ['Registrar', 'Cashier', 'Teacher', 'Principal', 'Auditor']) {
    const person = await must(admin, '/api/tenants/members', { email: `${role.toLowerCase()}@${school}.example`, roleIds: [roles.find(r => r.name.endsWith(role)).id] });
    await must(admin, `/api/users/${person.userId}/password`, { newPassword: t.staffPassword });
  }
  const principal = await t.signInToApi(school, 'principal');
  const made = async (contentType, data) => (await must(principal, '/api/contents', { contentType, data })).id;
  await made('school-profile', { Name: 'Kunwari School (made up)' });
  const year = await made('school-year', { StartYear: 2026, AgeCutOff: '2026-10-31', StartsOn: '2026-06-08', EndsOn: '2027-04-09', EnrolmentOpensOn: '2026-05-04' });
  for (const [i, [StartsOn, EndsOn]] of [['2026-06-08', '2026-09-18'], ['2026-09-21', '2026-12-18'], ['2027-01-04', '2027-04-09']].entries()) await made('school-term', { SchoolYear: year, Number: i + 1, Name: `Term ${i + 1}`, StartsOn, EndsOn });
  return school;
}

module.exports = { hands, chargeOnly, schoolOfToday };
