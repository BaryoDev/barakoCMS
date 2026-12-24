import { Refused, get } from '../api.js';
import { button, fill, h, linkButton, message, select, top } from '../dom.js';
import { kept } from '../records.js';
import { count, ownNames, sectionName, shortDate, statusWords, yearName } from '../words.js';
import { awardsPart } from './awards.js';
import { cardPage } from './card.js';
import { mySections } from './attendance.js';
import { partButtons } from './parts.js';

const YEAR = 'year';

async function sectionPart(office, { section, term }) {
  const [sections, found] = await Promise.all([mySections(office), kept('school-term', { SchoolYear: office.year.id })]);
  if (!sections.length) return h('p.note', null, office.me.isTeacher ? 'You are not the adviser of a section in this school year. Only the adviser sees all grades of a section.' : 'There is no section yet. Add one under School set-up.');
  const terms = [...found].sort((a, b) => a.Number - b.Number);
  if (!terms.length) return h('p.note', null, 'This school year has no terms yet. The registrar adds them under School set-up.');
  const open = sections.find(s => s.id === section) ?? sections[0];
  const box = h('div', { id: 'section-grades' });
  let answer;
  try {
    answer = await get(`/api/schools/sections/${open.id}/grades`);
  } catch (problem) {
    if (!(problem instanceof Refused) || problem.status !== 409) throw problem;
    answer = null;
    fill(box, message('The grades of this section cannot be worked out', problem.reasons.map(r => r.text)));
  }
  const hasYear = answer?.learners.some(l => l.yearEnd);
  let shown = terms.find(t => String(t.Number) === String(term)) ?? (term === YEAR && hasYear ? YEAR : terms[0]);
  const draw = () => {
    const pick = (value, text) => button(text, () => { shown = value; draw(); }, { 'aria-current': shown === value ? 'true' : null, 'data-term': value === YEAR ? YEAR : value.Number });
    fill(box, h('div.sub', { role: 'group', 'aria-label': 'Term' }, terms.map(t => pick(t, t.Name)), hasYear && pick(YEAR, 'End of the year')),
      answer.notes.length > 0 && h('div.note.space-below', null, answer.notes.map(n => h('p', null, n))),
      answer.learners.length ? sheet(office, open.id, answer, shown) : h('p.hint', null, 'Nobody is enrolled in this section yet.'));
  };
  if (answer) draw();
  return [
    h('div.top', null, h('div', null, h('label', { for: 'card-section' }, 'Section'),
      select(sections.map(s => [s.id, sectionName(s)]), open.id, { id: 'card-section', onchange: e => office.go('cards', { section: e.target.value }) })),
      h('div.actions', null, button('Print', () => window.print()))),
    box,
  ];
}

// One column for each learning area: those of the section, and then what somebody was graded in only before.
function columnsOf(answer, shown) {
  const names = new Map();
  if (shown === YEAR) for (const f of answer.learners.flatMap(l => l.yearEnd?.finals ?? [])) names.set(f.learningArea, { key: f.learningArea, name: f.learningArea });
  else {
    for (const a of answer.learningAreas) names.set(a.classId, { key: a.classId, name: a.learningArea, area: a, lock: a.terms.find(t => t.term === shown.Number) });
    for (const g of answer.learners.flatMap(l => l.grades)) if (g.term === shown.Number && !names.has(g.classId)) names.set(g.classId, { key: g.classId, name: g.learningArea });
  }
  return [...names.values()];
}

function sheet(office, section, answer, shown) {
  const atEnd = shown === YEAR;
  const columns = columnsOf(answer, shown);
  const valueOf = (l, c) => atEnd ? l.yearEnd?.finals.find(f => f.learningArea === c.key) : l.grades.find(g => g.term === shown.Number && g.classId === c.key);
  const cell = (l, c) => {
    const g = valueOf(l, c);
    const text = !g ? '' : g.rating ? g.rating.code : g.grade == null ? 'None yet' : String(g.grade);
    return h('td', { class: g && text === 'None yet' ? 'excused' : null }, text, g?.passed === false && h('small', null, 'Not passed'), atEnd && g && !g.counts && h('small', null, 'Not in the average'), g?.needsDecision && h('small', null, 'Waits for the principal'), g?.changedAfterLock && h('small', null, 'Changed since'));
  };
  const names = ownNames(answer.learners.map(l => ({ id: l.enrolmentId, name: l.displayName })), l => l.name);
  const why = answer.learners.map(l => [l, columns.map(c => [c, valueOf(l, c)]).filter(([, g]) => g && g.grade == null && !g.rating && g.reasons.length)]).filter(([, missing]) => missing.length);
  const later = atEnd ? [] : answer.learners.flatMap(l => columns.map(c => [l, c, valueOf(l, c)?.changedAfterLock]).filter(([, , said]) => said));
  return [
    h('div.scroll', null, h('table.sheet', { id: 'section-sheet' },
      h('thead', null, h('tr', null, h('th.name', { scope: 'col' }, 'Learner'), columns.map(c => h('th.item', { scope: 'col' }, c.name, c.area?.partOf && h('small', null, `Part of ${c.area.partOf}`), c.area?.teacherName && h('small', null, c.area.teacherName), c.lock && h('small', null, c.lock.locked ? 'Locked' : 'Open'))), atEnd && h('th.item', { scope: 'col' }, 'General average'))),
      h('tbody', null, answer.learners.map(l => h('tr', { 'data-enrolment': l.enrolmentId },
        h('th.name', { scope: 'row' }, l.status === 'Moved' ? names.get(l.enrolmentId) : linkButton(names.get(l.enrolmentId), () => office.go('cards', { section, enrolment: l.enrolmentId, ...(!atEnd && { term: shown.Number }) }), { 'data-card': l.enrolmentId }),
          l.status !== 'Enrolled' && h('small', null, `${statusWords(l.status)}${l.leftOn ? `, ${shortDate(l.leftOn)}` : ''}`)),
        columns.map(c => cell(l, c)), atEnd && h('td', null, h('b', null, l.yearEnd ? l.yearEnd.generalAverage ?? 'None yet' : ''))))))),
    h('p.hint.space-above.on-screen', null, 'Open a learner to see the report card.'),
    later.length > 0 && h('div.note.space-above', { id: 'after-lock' }, h('p', null, h('b', null, 'Changed since the lock')), h('ul.plain', null, later.map(([l, c, said]) => h('li', null, `${names.get(l.enrolmentId)}, ${c.name}: ${said}`)))),
    why.length > 0 && h('details.space-above', { id: 'why-missing' }, h('summary', null, `Why ${count(why.length, 'learner')} ${why.length === 1 ? 'has' : 'have'} a grade missing`),
      why.map(([l, missing]) => [h('p.space-above', null, h('b', null, names.get(l.enrolmentId))), h('ul.plain', null, missing.map(([c, g]) => h('li', null, `${c.name}: ${g.reasons.join(' ')}`)))])),
  ];
}

const PARTS = [
  { id: 'sections', label: 'Grades of a section', shows: () => true, draw: sectionPart },
  { id: 'awards', label: 'Awards', shows: me => me.can('read_awards'), draw: awardsPart },
];

export const cards = {
  id: 'cards', label: 'Report cards', shows: me => me.reads('section') && me.can('read_grades'),
  async draw(office, more) {
    if (!office.year) return [top('Report cards', 'There is no school year yet.')];
    if (more.enrolment) return cardPage(office, more);
    const parts = PARTS.filter(p => p.shows(office.me));
    const open = parts.find(p => p.id === more.part) ?? parts[0];
    return [top('Report cards', `${open.id === 'awards' ? 'Academic awards' : 'All grades of a section'}, ${yearName(office.year.StartYear)}.`), parts.length > 1 && partButtons(office, 'cards', parts, open), await open.draw(office, more)];
  },
};
