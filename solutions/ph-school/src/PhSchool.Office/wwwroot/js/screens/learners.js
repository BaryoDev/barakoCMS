import { button, fill, h, linkButton, mainButton, table, top } from '../dom.js';
import { editor, panel } from '../editor.js';
import { kept, learners as allLearners, nameOf } from '../records.js';
import { byName, count, grade, sectionName, statusKind, statusWords, yearName } from '../words.js';
import { learnerPage } from './learner.js';

const FIRST = 50;
export const statusTag = status => h(`span.tag.${statusKind(status)}`, { 'data-status': status }, statusWords(status));

// The search runs in the page. A name in an address would end up in logs and in the browser's history.
export async function learnerSearch(office, { onpick, action, keep = () => true, columns = [], note, wait }) {
  const [{ list }, enrolments, sections] = await Promise.all([
    allLearners(),
    office.year && office.me.reads('enrolment') ? kept('enrolment', { SchoolYear: office.year.id }) : [],
    office.year && office.me.reads('section') ? kept('section', { SchoolYear: office.year.id }) : [],
  ]);
  const sectionOf = new Map(sections.map(s => [s.id, s]));
  const now = new Map();
  for (const e of enrolments) if (!now.has(e.Learner) || e.state !== 'Cancelled') now.set(e.Learner, e);
  const rows = list.map(l => ({ ...l, name: nameOf(l), enrolment: now.get(l.id) })).filter(keep).sort((a, b) => byName(a.name, b.name));
  const results = h('div', { id: 'found' });
  let shown = FIRST;

  const draw = () => {
    const words = search.value.toLowerCase().split(/[\s,]+/).filter(Boolean);
    const found = rows.filter(r => words.every(w => `${r.LastName} ${r.FirstName} ${r.MiddleName ?? ''} ${r.NameExtension ?? ''} ${r.Lrn ?? ''}`.toLowerCase().includes(w)));
    fill(results,
      h('p.hint.space-below', { role: 'status' }, wait && !words.length ? 'Type a name to begin.' : `${count(found.length, 'learner')} found.`),
      !(wait && !words.length) && table({ id: 'learners', empty: 'No learner matches. Try only part of the name.' }, [
        { label: 'Name', cell: r => linkButton(r.name, () => onpick(r), { 'data-learner': r.id }) },
        ...(rows.some(r => r.Lrn) ? [{ label: 'LRN', cell: r => r.Lrn ?? 'None yet' }] : []),
        { label: office.year ? `In ${yearName(office.year.StartYear)}` : 'This year', cell: r => r.enrolment
          ? [statusTag(r.enrolment.state), h('small', null, r.enrolment.Section ? sectionName(sectionOf.get(r.enrolment.Section)) : grade(r.enrolment.GradeLevel))] : 'Not enrolled' },
        ...columns,
      ], found.slice(0, shown)),
      found.length > shown && h('p.space-above', null, button(`Show ${Math.min(FIRST, found.length - shown)} more`, () => { shown += FIRST; draw(); })));
  };
  const search = h('input', { id: 'search', type: 'search', autocomplete: 'off', oninput: () => { shown = FIRST; draw(); } });
  draw();
  return [h('div.top', null, h('div', null, h('label', { for: 'search' }, 'Find a learner by name or LRN'), search, note && h('p.hint', null, note)), action), results];
}

async function list(office) {
  const adding = h('div');
  const add = async () => {
    const node = await editor({
      type: 'learner', leaveOut: ['HealthNotes'], action: 'Add the learner', cancel: () => fill(adding),
      after: id => office.go('learners', { learner: id }, 'The learner is added. The next step is the application.'),
    });
    fill(adding, panel('Add a learner', node, 'Look for the name first, so nobody is added twice.'));
    node.querySelector('input').focus();
  };
  return [
    top('Learners', office.year ? null : 'Set up a school year first, so learners can be enrolled in it.'),
    adding,
    await learnerSearch(office, {
      onpick: r => office.go('learners', { learner: r.id }),
      action: office.me.creates('learner') && mainButton('Add a learner', add, { id: 'add-learner' }),
    }),
  ];
}

export const learners = {
  id: 'learners', label: 'Learners', shows: me => me.reads('learner'),
  draw: (office, { learner }) => learner ? learnerPage(office, learner) : list(office),
};

