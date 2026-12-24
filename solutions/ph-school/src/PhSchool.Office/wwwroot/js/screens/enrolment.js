import { button, fill, h, linkButton, table, top } from '../dom.js';
import { sectionName } from '../editor.js';
import { kept, learners, nameOf, sortByLearner } from '../records.js';
import { count, grade, shortDate, statusWords, yearName } from '../words.js';

const ORDER = ['Applied', 'Assessed', 'Enrolled', 'Completed', 'TransferredOut', 'Dropped', 'Cancelled'];

async function draw(office) {
  if (!office.year) return [top('Enrolment', 'There is no school year yet. Add one under School set-up.')];
  const where = { SchoolYear: office.year.id };
  const [{ byId }, enrolments, sections] = await Promise.all([learners(), kept('enrolment', where), kept('section', where)]);
  const sectionOf = new Map(sections.map(s => [s.id, s]));
  const box = h('div');
  const show = status => {
    const rows = sortByLearner(enrolments.filter(e => e.state === status), e => byId.get(e.Learner));
    fill(box,
      h('div.sub', { role: 'group', 'aria-label': 'Status' }, ORDER.filter(s => s === status || enrolments.some(e => e.state === s)).map(s => button(
        `${statusWords(s)}: ${enrolments.filter(e => e.state === s).length}`, () => show(s), { 'aria-current': s === status ? 'true' : null, 'data-show': s }))),
      table({ id: 'enrolments', empty: 'Nobody has this status.' }, [
        { label: 'Learner', cell: e => linkButton(nameOf(byId.get(e.Learner)), () => office.go('learners', { learner: e.Learner })) },
        { label: 'Section', cell: e => e.Section ? sectionName(sectionOf.get(e.Section)) : `${grade(e.GradeLevel)}, no section yet` },
        { label: 'Date', cell: e => shortDate(e.LeftOn ?? e.CompletedOn ?? e.EnrolledOn ?? e.AssessedOn) },
      ], rows));
  };
  show(ORDER.find(s => enrolments.some(e => e.state === s)) ?? 'Applied');
  const filled = sections.map(s => ({ ...s, taken: enrolments.filter(e => e.Section === s.id && e.state === 'Enrolled').length }))
    .sort((a, b) => a.GradeLevel - b.GradeLevel || (a.Name < b.Name ? -1 : 1));
  return [
    top('Enrolment', `${count(enrolments.filter(e => e.state === 'Enrolled').length, 'learner')} enrolled in ${yearName(office.year.StartYear)}. To add an application, open the learner first.`,
      office.me.creates('enrolment') && button('Find a learner', () => office.go('learners'))),
    box,
    h('section.gap', null, table({ caption: 'Seats', id: 'seats', empty: 'No section yet. Add one under School set-up.' }, [
      { label: 'Section', cell: s => sectionName(s) }, { label: 'Enrolled', num: true, cell: s => String(s.taken) },
      { label: 'Seats', num: true, cell: s => s.Capacity ? String(s.Capacity) : 'No limit set' },
    ], filled)),
  ];
}

export const enrolment = { id: 'enrolment', label: 'Enrolment', shows: me => me.reads('enrolment') && (me.can('take_enrolment_step') || me.can('read_learner_record')), draw };
