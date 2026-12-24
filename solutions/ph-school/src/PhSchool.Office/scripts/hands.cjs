// Who does the set-up of a part, and a way to add an entry that must work.
async function hands(t) {
  const api = await t.signInToApi('sample-one', 'registrar');
  const teacher = await t.signInToApi('sample-one', 'teacher');
  const cashier = await t.signInToApi('sample-one', 'cashier');
  const made = async (as, contentType, data) => {
    const answer = await as.ask('POST', '/api/contents', { contentType, data });
    t.is(`made ${contentType}`, answer.status, 200);
    return answer.body.id;
  };
  const year = (await api.get('/api/contents?contentType=school-year&filter[StartYear][eq]=2027')).items[0].id;
  const Teacher = (await teacher.get('/api/me')).userId;
  const enrol = async (section, level, names) => {
    const learners = [];
    for (const LastName of names) {
      const learner = await made(api, 'learner', { LastName, FirstName: 'Subok', Sex: 'male', BirthDate: '2015-03-04' });
      learners.push(await made(api, 'enrolment', { Learner: learner, SchoolYear: year, GradeLevel: level, Origin: 'new', Section: section }));
    }
    t.is('charged', (await cashier.ask('POST', '/api/schools/assessments', { schoolYear: 2027, gradeLevel: level, on: '2027-06-10' })).status, 200);
    for (const id of learners) t.is('enrolled', (await api.ask('POST', `/api/schools/enrolments/${id}/steps`, { to: 'Enrolled', on: '2027-06-14', sectionId: section })).status, 200);
    return learners;
  };
  const terms = (await api.get(`/api/contents?contentType=school-term&filter[SchoolYear][eq]=${year}`)).items.sort((a, b) => a.data.Number - b.data.Number).map(x => x.id);
  return { api, teacher, made, year, terms, Teacher, enrol };
}

module.exports = { hands };
