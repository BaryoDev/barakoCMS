import { get } from '../api.js';
import { button, fill, h, linkButton, table, top } from '../dom.js';
import { kept, toldApart } from '../records.js';
import { count, grade, sectionName, statusWords, yearName } from '../words.js';

const PART = 100;

async function draw(office) {
  if (!office.year) return [top('Enrolment', 'There is no school year yet. Add one under School set-up.')];
  const ask = (status, page, size = PART) => get(`/api/schools/enrolments?schoolYear=${office.year.StartYear}${status ? `&status=${status}` : ''}&page=${page}&pageSize=${size}`);
  const [year, sections] = await Promise.all([ask(null, 1, 1), kept('section', { SchoolYear: office.year.id })]);
  const seats = new Map(sections.map(s => [s.id, s.Capacity]));
  const box = h('div');

  async function show(status, rows = [], page = 1) {
    box.classList.add('busy');
    let answer;
    try { answer = await ask(status, page); } finally { box.classList.remove('busy'); }
    const all = [...rows, ...answer.items];
    const names = await toldApart(all.map(e => ({ id: e.enrolmentId, learner: e.learnerId, name: e.displayName })), office.me.reads('learner'));
    const left = answer.totalItems - page * PART;
    fill(box,
      h('div.sub', { role: 'group', 'aria-label': 'Status' }, answer.counts.filter(c => c.count || c.status === status).map(c => button(
        `${statusWords(c.status)}: ${c.count}`, () => show(c.status), { 'aria-current': c.status === status ? 'true' : null, 'data-show': c.status }))),
      table({ id: 'enrolments', empty: 'Nobody has this status.' }, [
        { label: 'Learner', cell: e => linkButton(names.get(e.enrolmentId), () => office.go('learners', { learner: e.learnerId })) },
        { label: 'Section', cell: e => e.section ? sectionName({ GradeLevel: e.gradeLevel, Name: e.section }) : `${grade(e.gradeLevel)}, no section yet` },
      ], all),
      left > 0 && h('p.actions.space-above.on-screen', null, h('span', null, `${all.length} of ${answer.totalItems} shown.`), button(`Show ${Math.min(left, PART)} more`, () => show(status, all, page + 1), { id: 'more-enrolments' })));
  }
  await show(year.counts.find(c => c.count)?.status ?? 'Applied');

  return [
    top('Enrolment', `${count(year.counts.find(c => c.status === 'Enrolled').count, 'learner')} enrolled in ${yearName(office.year.StartYear)}. To add an application, open the learner first.`,
      office.me.creates('enrolment') && button('Find a learner', () => office.go('learners'))),
    box,
    h('section.gap', null, table({ caption: 'Seats', id: 'seats', empty: 'No section yet. Add one under School set-up.' }, [
      { label: 'Section', cell: s => sectionName({ GradeLevel: s.gradeLevel, Name: s.name }) }, { label: 'Enrolled', num: true, cell: s => String(s.enrolled) },
      { label: 'Seats', num: true, cell: s => seats.get(s.sectionId) ? String(seats.get(s.sectionId)) : 'No limit set' },
    ], year.sections)),
  ];
}

export const enrolment = { id: 'enrolment', label: 'Enrolment', shows: me => me.can('find_any_learner') && me.reads('enrolment') && me.reads('section') && (me.can('take_enrolment_step') || me.can('read_learner_record')), draw };
