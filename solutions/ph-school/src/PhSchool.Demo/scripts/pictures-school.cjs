// Fills a school with made-up records, for the pictures of the staff screens. Nobody here is a real person.
const { randomBytes, randomUUID } = require('node:crypto');

const YEAR = 2026;
const NAME = 'Kunwari Academy (made up)';
const TEACHER = 'Gng. Pisara';
const ROSTER = [
  ['Bakya', 'Andoy', 'Tabo', 'male', '2014-03-14', 93], ['Kutsara', 'Benjo', 'Mangkok', 'male', '2013-11-02', 86],
  ['Parol', 'Carlito', 'Kandila', 'male', '2014-01-27', 81], ['Salakot', 'Dindo', 'Kapote', 'male', '2013-09-09', 90],
  ['Walis', 'Edong', 'Pandakot', 'male', '2014-05-21', 76], ['Banig', 'Luningning', 'Unan', 'female', '2014-02-08', 88],
  ['Kaldero', 'Mayumi', 'Sandok', 'female', '2013-12-19', 97], ['Payong', 'Nenita', 'Bota', 'female', '2014-04-03', 79],
  ['Suklay', 'Perlita', 'Salamin', 'female', '2013-10-30', 84], ['Tsinelas', 'Rosing', 'Medyas', 'female', '2014-06-01', 95],
];
const APPLICANT = ['Duyan', 'Ligaya', 'Kumot', 'female', '2014-07-12'];
const TERMS = [['First term', '2026-06-08', '2026-09-18'], ['Second term', '2026-09-28', '2026-12-18'], ['Third term', '2027-01-11', '2027-04-02']];
const SUBJECTS = [
  ['FIL', 'Filipino'], ['ENG', 'English'], ['MATH', 'Mathematics'], ['SCI', 'Science'], ['AP', 'Araling Panlipunan'], ['VE', 'Values Education'], ['TLE', 'TLE'],
];
const ITEMS = [
  ['Quiz 1', 'written-work', 20, 14], ['Quiz 2', 'written-work', 15, 28], ['Project', 'performance-task', 50, 39],
  ['Summative Test 1', 'summative-test-1', 30, 42], ['Summative Test 2', 'summative-test-2', 30, 63], ['Term Examination', 'term-examination', 50, 72],
];
const FEES = [['TUITION', 'Tuition', 32000, 'tuition'], ['MISC', 'Miscellaneous fees', 8450, 'other'], ['BOOKS', 'Books', 5275.5, 'other'], ['POWER', 'Aircon and light', 1200, 'other']];
const HOLDERS = [0, 2, 4, 5, 7, 9];
const VOUCHER = 8000;
const STAFF = { Principal: 'G. Yeso', Registrar: 'Gng. Lapis', Cashier: 'G. Barya', Teacher: TEACHER };
const PROGRAMME = 'sample-voucher';

const later = (day, days) => new Date(Date.parse(day) + days * 86_400_000).toISOString().slice(0, 10);
const classDays = ([, from, to]) => {
  const days = [];
  for (let day = from; day <= to; day = later(day, 1)) if (![0, 6].includes(new Date(day).getUTCDay())) days.push(day);
  return days;
};

// Somebody who works with the server as one member of the staff. An answer that is not a success stops the script.
async function signIn(url, school, username, password) {
  const headers = { 'X-Tenant': school, 'Content-Type': 'application/json' };
  const send = async (method, where, body, more) => {
    const answer = await fetch(url + where, { method, headers: { ...headers, ...more }, body: body && JSON.stringify(body) });
    const text = await answer.text();
    if (!answer.ok) throw new Error(`${username} ${method} ${where}: ${answer.status} ${text.slice(0, 600)}`);
    return text ? JSON.parse(text) : null;
  };
  const { token } = await send('POST', '/api/auth/login', { username, password });
  const as = { Authorization: `Bearer ${token}` };
  const post = (where, body = {}) => send('POST', where, body, as);
  return {
    post,
    get: where => send('GET', where, undefined, as),
    put: (where, body) => send('PUT', where, body, as),
    add: async (contentType, data) => (await post('/api/contents', { contentType, data })).id,
    addAll: async (contentType, rows) => {
      for (let i = 0; i < rows.length; i += 50) await post('/api/contents/batch', { steps: rows.slice(i, i + 50).map(data => ({ op: 'create', id: randomUUID(), contentType, data })) });
    },
  };
}

async function openSchool(url, adminPassword, school) {
  const password = `Aa1-${randomBytes(18).toString('hex')}`;
  const boss = await signIn(url, 'default', 'admin', adminPassword);
  await boss.post('/api/tenants', { handle: school, name: NAME });
  const admin = await signIn(url, school, 'admin', adminPassword);
  await admin.post('/api/schools/setup');
  const roles = (await admin.get('/api/tenants/members/roles?pageSize=100')).items.filter(r => r.id.startsWith('7b1f0c10'));
  for (const [role, displayName] of Object.entries(STAFF)) {
    const person = await admin.post('/api/tenants/members', { email: `${role.toLowerCase()}@${school}.example`, roleIds: [roles.find(r => r.name.endsWith(role)).id] });
    await admin.post(`/api/users/${person.userId}/password`, { newPassword: password });
    await (await signIn(url, school, `${role.toLowerCase()}@${school}.example`, password)).put('/api/me/profile', { displayName });
  }
  return password;
}

async function signInAll(url, school, password) {
  const staff = {};
  for (const role of Object.keys(STAFF).map(r => r.toLowerCase())) staff[role] = await signIn(url, school, `${role}@${school}.example`, password);
  return staff;
}

async function setUp({ principal, teacher }) {
  await principal.add('school-profile', { Name: NAME });
  const year = await principal.add('school-year', { StartYear: YEAR, AgeCutOff: '2026-10-31', EnrolmentOpensOn: '2026-05-04', StartsOn: TERMS[0][1], EndsOn: TERMS[2][2] });
  const terms = [];
  for (const [i, term] of TERMS.entries()) terms.push(await principal.add('school-term', { SchoolYear: year, Number: i + 1, Name: term[0], StartsOn: term[1], EndsOn: term[2], ClassDays: classDays(term).length }));
  await principal.add('grading-policy', { SchoolYear: year, Adoption: 'as-written' });
  const Teacher = (await teacher.get('/api/me')).userId;
  const section = await principal.add('section', { Name: 'Sampaguita', GradeLevel: 7, SchoolYear: year, Adviser: Teacher, AdviserName: TEACHER, Capacity: 40 });
  const classes = [];
  for (const [Code, Name] of SUBJECTS) classes.push(await principal.add('class', { Subject: await principal.add('subject', { Code, Name }), Section: section, Teacher, TeacherName: TEACHER }));
  for (const [Code, Name, Amount, Category] of FEES) await principal.add('fee-schedule-line', { SchoolYear: year, GradeLevel: 7, Code, Name, Amount, Category });
  const plan = await principal.add('payment-plan', { SchoolYear: year, Code: 'THREE', Name: 'Down payment and three dates', Remainder: 'first-instalments', DownPayment: 10000, DownPaymentOn: '2026-06-15' });
  for (const [i, DueOn] of ['2026-08-14', '2026-10-15', '2027-01-15'].entries()) await principal.add('payment-plan-date', { Plan: plan, Number: i + 1, DueOn });
  for (const [Code, Name] of [['birth', 'Birth certificate'], ['card', 'Report card from last year']]) await principal.add('document-requirement', { SchoolYear: year, Code, Name, NeededFor: 'enrolment', Blocks: false });
  return { year, terms, section, classes, plan };
}

async function addProgramme({ principal }, { year }) {
  const programme = await principal.add('voucher-programme', { SchoolYear: year, Code: PROGRAMME, Name: 'Sample voucher (made up)' });
  const rules = [
    { Term: 'grades', FromGrade: 7, ToGrade: 10 }, { Term: 'cut-off', On: '2026-09-15' }, { Term: 'published-amount', FromGrade: 7, ToGrade: 10, Amount: VOUCHER },
    { Term: 'instalments-per-year', Count: 1 }, { Term: 'lrn-required', Yes: true }, { Term: 'uses-slots', Yes: true }, { Term: 'ceiling', Text: 'tuition-only' }, { Term: 'days-to-pay', Count: 60 },
  ];
  for (const rule of rules) await principal.add('programme-term', { ...rule, Programme: programme, SourceStatus: 'school-policy', SourceTitle: 'Invented for this made-up school' });
  await principal.add('slot-allotment', { Programme: programme, Slots: 10 });
}

async function addLearners({ registrar, cashier }, { year, section, plan }) {
  const learners = [];
  for (const [i, [LastName, FirstName, MiddleName, Sex, BirthDate]] of [...ROSTER, APPLICANT].entries()) {
    const Lrn = `9999000001${String(i + 1).padStart(2, '0')}`;
    const learner = await registrar.add('learner', { Lrn, LastName, FirstName, MiddleName, Sex, BirthDate, Address: `${i + 1} Kathang-isip Street` });
    await registrar.add('guardian', { Learner: learner, Name: `Aling ${MiddleName} ${LastName}`, Relationship: 'Mother', Phone: '0000 000 0000' });
    await registrar.add('learner-document', { Learner: learner, Kind: 'birth', Status: 'received', ReceivedOn: '2026-05-11' });
    const enrolment = await registrar.add('enrolment', { Learner: learner, SchoolYear: year, GradeLevel: 7, Section: section, Origin: 'new' });
    if (HOLDERS.includes(i)) await registrar.add('subsidy-grant', { Enrolment: enrolment, Program: PROGRAMME, CertificateNumber: `SAMPLE-CERT-${i + 1}`, Amount: VOUCHER, Status: 'active' });
    learners.push({ learner, enrolment, Lrn, name: LastName });
  }
  const applicant = learners.pop();
  await cashier.post('/api/schools/assessments', { schoolYear: YEAR, gradeLevel: 7, on: '2026-06-02', planId: plan });
  for (const { enrolment } of learners) await registrar.post(`/api/schools/enrolments/${enrolment}/steps`, { to: 'Enrolled', on: TERMS[0][1], sectionId: section });
  return { learners, applicant };
}

async function addPayments({ cashier }, learners) {
  for (const [i, { enrolment }] of learners.entries()) {
    const paid = [['2026-06-08', 10000], ...(i % 3 === 2 ? [] : [['2026-08-12', 9925.5]]), ...(i % 2 ? [] : [['2026-10-13', 9500]])];
    for (const [k, [paidOn, amount]] of paid.entries()) await cashier.post(`/api/schools/enrolments/${enrolment}/payments`, { amount, paidOn, receiptNumber: `OR-${1001 + i * 10 + k}`, method: 'cash' });
  }
}

// One learner on the bill has not enrolled and one LRN is typed wrong, so that the check has something to find.
async function addBill({ registrar }, { year }, learners, applicant) {
  const bill = await registrar.add('billing-statement', { SchoolYear: year, Program: PROGRAMME, Number: 'BILL-1', BilledOn: '2026-09-30', DocumentsCompleteOn: '2026-10-05' });
  const lines = [...HOLDERS.map(i => [learners[i], `SAMPLE-CERT-${i + 1}`]), [applicant, 'SAMPLE-CERT-11']];
  for (const [i, [{ learner, Lrn }, CertificateNumber]] of lines.entries()) await registrar.add('billing-line', { Statement: bill, Learner: learner, Lrn: i === 2 ? `${Lrn.slice(0, 11)}8` : Lrn, CertificateNumber, GradeLevel: 7, Amount: VOUCHER, Status: 'sent' });
  await registrar.add('billing-summary-line', { Statement: bill, GradeLevel: 7, Learners: lines.length, Total: VOUCHER * lines.length });
}

async function addAttendance({ teacher }, { section }, learners) {
  const markOf = (n, i) => ((n * 7 + i * 3) % 53 === 0 ? 'absent' : (n * 5 + i * 11) % 47 === 0 ? 'late' : 'present');
  const days = TERMS.flatMap(classDays);
  await teacher.addAll('attendance-day', days.flatMap((Day, n) => learners.map(({ enrolment }, i) => ({ Enrolment: enrolment, Section: section, Day, Mark: markOf(n, i) }))));
}

async function addScores({ teacher }, { classes, terms }, learners) {
  for (const [c, cls] of classes.entries()) for (const [t, term] of terms.entries()) {
    const rows = [];
    for (const [k, [Title, Component, HighestPossibleScore, after]] of ITEMS.entries()) {
      const Item = await teacher.add('class-record-item', { Class: cls, Term: term, Title, Component, HighestPossibleScore, GivenOn: later(TERMS[t][1], after) });
      for (const [i, { enrolment }] of learners.entries()) {
        const level = Math.min(100, ROSTER[i][5] + ((c * 5 + t * 3 + k * 7 + i * 2) % 9) - 4);
        rows.push({ Item, Class: cls, Enrolment: enrolment, Points: Math.round(HighestPossibleScore * level / 100) });
      }
    }
    await teacher.addAll('score', rows);
  }
}

/** A school in the middle of its work: nothing is locked and no card is given out yet. */
async function makeSchool(url, adminPassword, school) {
  const password = await openSchool(url, adminPassword, school);
  const staff = await signInAll(url, school, password);
  const made = await setUp(staff);
  await addProgramme(staff, made);
  const { learners, applicant } = await addLearners(staff, made);
  await addPayments(staff, learners);
  await addBill(staff, made, learners, applicant);
  await addAttendance(staff, made, learners);
  await addScores(staff, made, learners);
  return { ...made, school, password, learners };
}

const step = (as, cls, term, what, body) => as.post(`/api/schools/classes/${cls}/terms/${term}/${what}`, body);

/** The year is over: a card given out, a score put right, the card given out again, and the answers for the awards. */
async function finishYear(url, { school, password, classes, terms, learners }) {
  const { teacher, principal, registrar } = await signInAll(url, school, password);
  const give = () => registrar.post(`/api/schools/enrolments/${learners[0].enrolment}/report-cards`, { throughTerm: 1, comment: 'Andoy asks good questions and helps his seatmates.' });
  for (const cls of classes) await step(teacher, cls, terms[0], 'lock');
  await give();
  const [filipino] = classes;
  await step(principal, filipino, terms[0], 'reopening', { reason: 'One score was typed in the wrong row.' });
  const scores = (await teacher.get(`/api/contents?contentType=score&filter[Class][eq]=${filipino}&filter[Enrolment][eq]=${learners[0].enrolment}&pageSize=100`)).items;
  const items = (await teacher.get(`/api/contents?contentType=class-record-item&filter[Class][eq]=${filipino}&filter[Term][eq]=${terms[0]}&pageSize=100`)).items;
  const exam = scores.find(s => s.data.Item === items.find(i => i.data.Component === 'term-examination').id);
  await teacher.put(`/api/contents/${exam.id}`, { data: { ...exam.data, Points: 35 } });
  await step(teacher, filipino, terms[0], 'lock');
  await give();
  for (const term of terms.slice(1)) for (const cls of classes) await step(teacher, cls, term, 'lock');
  for (const [i, { enrolment }] of learners.entries()) if (i !== 3) await principal.add('award-clearance', { Enrolment: enrolment, HasDerogatoryRecord: false });
}

module.exports = { makeSchool, finishYear };
