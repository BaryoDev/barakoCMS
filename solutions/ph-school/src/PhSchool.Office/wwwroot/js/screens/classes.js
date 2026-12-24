import { Refused, get } from '../api.js';
import { button, done, fill, h, linkButton, message, table, top } from '../dom.js';
import { classList, kept } from '../records.js';
import { byName, count, sectionName, statusWords, today, yearName } from '../words.js';
import { forgetAll, mayLeave } from '../work.js';
import { gradesPart } from './grades.js';
import { hasRatings, ratingsPart } from './ratings.js';
import { scoresPart } from './scores.js';

async function classesOf(office) {
  const [classes, sections, subjects] = await Promise.all([kept('class'), kept('section', { SchoolYear: office.year.id }), kept('subject')]);
  return classes.map(c => ({ ...c, section: sections.find(s => s.id === c.Section), subject: subjects.find(s => s.id === c.Subject)?.Name ?? 'Unknown subject' }))
    .filter(c => c.section)
    .sort((a, b) => a.section.GradeLevel - b.section.GradeLevel || byName(a.section.Name, b.section.Name) || byName(a.subject, b.subject));
}

async function list(office) {
  const rows = await classesOf(office);
  const mine = office.me.isTeacher;
  return [
    top(mine ? 'My classes' : 'Classes', mine ? `The classes you teach in ${yearName(office.year.StartYear)}.` : 'Open a class to see its learners, scores and grades. Only its own teacher can type scores.'),
    table({ id: 'classes', empty: mine ? 'No class has your name yet. Ask the registrar to set you as its teacher.' : 'No class yet. Add one under School set-up.' }, [
      { label: 'Class', cell: c => linkButton(c.subject, () => office.go('classes', { cls: c.id }), { 'data-class': c.id }) },
      { label: 'Section', cell: c => sectionName(c.section) },
      ...(mine ? [] : [{ label: 'Teacher', cell: c => c.TeacherName ?? 'Name not typed yet' }]),
    ], rows),
  ];
}

const currentTerm = terms => { const day = today(); return terms.find(t => t.StartsOn <= day && day <= t.EndsOn) ?? terms[0]; };

const peoplePart = async page => h('section', { id: 'class-list' }, table({ caption: 'Class list', empty: 'Nobody is enrolled in this section yet.' }, [
  { label: 'Name', cell: l => l.displayName }, { label: 'Sex', cell: l => l.sex }, { label: 'Status', cell: l => statusWords(l.status) },
], page.learners));

const PARTS = [
  { id: 'scores', label: 'Scores', draw: scoresPart, byTerm: true, when: page => !hasRatings(page) },
  { id: 'ratings', label: 'Ratings', draw: ratingsPart, byTerm: true, when: hasRatings },
  { id: 'grades', label: 'Term grades', draw: gradesPart, byTerm: true, shows: me => me.can('read_grades') },
  { id: 'people', label: 'Class list', draw: peoplePart },
];

/*
 * One open class. `sheet` holds the grades of every term as the server worked them out, with which terms are
 * locked. Whoever saves something that can change them sets it to null, and it is read again when it is shown.
 * `records` holds what was entered, by term.
 */
function pageOf(office, cls, terms) {
  const box = h('div');
  const parts = () => PARTS.filter(p => (!p.shows || p.shows(office.me)) && (!p.when || p.when(page)));
  let drawing = 0;
  const page = {
    office, cls, terms, box, term: null, part: PARTS[0], learners: [], records: new Map(), sheet: null,
    mayWrite: office.me.creates('score') && cls.Teacher === office.me.userId,
    isLocked: () => page.sheet?.answer?.terms.find(t => t.termId === page.term.id)?.locked === true,
    // The grade of this term came with the learner, from the section before or from another school.
    cameWithGrade: () => new Set((page.sheet?.answer?.learners ?? []).filter(l => l.grades.some(g => g.term === page.term.Number && !g.decision && (g.broughtFrom || g.fromSchool))).map(l => l.enrolmentId)),
    async readSheet() {
      if (page.sheet || !office.me.can('read_grades')) return;
      try {
        page.sheet = { answer: await get(`/api/schools/classes/${cls.id}/grades`) };
      } catch (problem) {
        if (!(problem instanceof Refused) || problem.status !== 409) throw problem;
        page.sheet = { problem };
      }
    },
    async draw(news) {
      const mine = ++drawing;
      box.classList.add('busy');
      try {
        if (page.part.byTerm) await page.readSheet();
        if (!parts().includes(page.part)) page.part = parts()[0];
        const inner = await page.part.draw(page);
        if (mine !== drawing) return;
        fill(box, choices(page, parts()), news && h('div.space-below', null, done(news)), inner);
        box.querySelector('.done')?.focus();
      } catch (problem) {
        if (!(problem instanceof Refused)) throw problem;
        if (mine === drawing) fill(box, choices(page, parts()), message('This could not be opened', problem.reasons.map(r => r.text)));
      } finally {
        if (mine === drawing) box.classList.remove('busy');
      }
    },
  };
  return page;
}

function choices(page, parts) {
  const move = change => () => { if (!mayLeave()) return; forgetAll(); Object.assign(page, change); page.draw(); };
  return h('div.choices', null,
    h('div.sub', { role: 'group', 'aria-label': 'Part of the class' }, parts.map(p => button(p.label, move({ part: p }), { 'aria-current': p === page.part ? 'true' : null, 'data-part': p.id }))),
    page.part.byTerm && h('div.sub', { role: 'group', 'aria-label': 'Term' }, page.terms.map(t => button(t.Name, move({ term: t }), { 'aria-current': t === page.term ? 'true' : null, 'data-term': t.Number }))));
}

async function onePage(office, { cls }) {
  const [classes, terms, learners] = await Promise.all([classesOf(office), kept('school-term', { SchoolYear: office.year.id }), classList(cls)]);
  const back = h('p', null, linkButton('Back to all classes', () => office.go('classes'), { id: 'back' }));
  const it = classes.find(c => c.id === cls);
  if (!it) return [back, message('This class is not one of yours in this school year', [])];
  const page = pageOf(office, it, [...terms].sort((a, b) => a.Number - b.Number));
  Object.assign(page, { learners, term: currentTerm(page.terms) });
  if (page.term) await page.draw();
  const here = learners.filter(l => l.status !== 'Moved').length;
  return [
    back, top(it.subject, `${sectionName(it.section)}, ${count(here, 'learner')}`, button('Print', () => window.print())),
    page.term ? page.box : [h('p.note.space-below', null, 'This school year has no terms yet. The registrar adds them under School set-up.'), await peoplePart(page)],
  ];
}

export const classes = {
  id: 'classes', label: 'Classes', shows: me => me.reads('class') && me.reads('score') && me.can('read_class_list'),
  draw: (office, more) => !office.year ? [top('Classes', 'There is no school year yet.')] : more.cls ? onePage(office, more) : list(office),
};
