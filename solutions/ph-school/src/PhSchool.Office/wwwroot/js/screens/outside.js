import { Refused } from '../api.js';
import { saveCells } from '../cells.js';
import { button, done, fill, h, linkButton, table } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { all, change, enrolmentsOf, kept, open } from '../records.js';
import { byName, count, sectionName } from '../words.js';

const TYPE = 'outside-grade';
const HINTS = { School: 'As it is written on the report card.', Evidence: 'Such as: report card of the other school, seen by the registrar.' };
const about = (field, label, value, max) => ({ name: field, label, value, max, required: true, hint: HINTS[field] });
const gradeBox = (name, label, value, required) => ({ name, label, type: 'whole', value, required });

// The term grades a learner brings from another school, typed from one report card at a time.
export async function outsideGrades(office, learner) {
  const box = h('section', { id: 'outside-grades' });
  const enrolment = (await enrolmentsOf(learner, office.year.id)).find(e => ['Enrolled', 'Completed'].includes(e.state));
  if (!enrolment?.Section) return null;
  const [every, subjects, years, sections] = await Promise.all([kept('class'), kept('subject'), kept('school-term', { SchoolYear: office.year.id }), kept('section', { SchoolYear: office.year.id })]);
  const terms = [...years].sort((a, b) => a.Number - b.Number);
  const subjectOf = c => subjects.find(s => s.id === c?.Subject)?.Name ?? 'Unknown subject';
  const classes = every.filter(c => c.Section === enrolment.Section).sort((a, b) => byName(subjectOf(a), subjectOf(b)));
  const termName = id => terms.find(t => t.id === id)?.Name ?? 'Another term';
  const load = () => all(TYPE, { Enrolment: enrolment.id });
  const mayAdd = office.me.creates(TYPE) && enrolment.state === 'Enrolled';
  // A class of the section the learner was in before is named with it.
  const place = g => { const c = every.find(x => x.id === g.Class); return c?.Section === enrolment.Section ? subjectOf(c) : `${subjectOf(c)}, ${sectionName(sections.find(s => s.id === c?.Section))}`; };

  async function draw(news, opened) {
    const rows = (await load()).filter(g => !g.Cancelled).sort((a, b) => terms.findIndex(t => t.id === a.Term) - terms.findIndex(t => t.id === b.Term) || byName(place(a), place(b)));
    if (!rows.length && !mayAdd) { fill(box); return; }
    const show = node => async () => { await draw(null, node()); box.querySelector('.panel input,.panel select,.panel button').focus(); };
    fill(box, h('div.top', null, h('div', null, h('h3', null, 'Grades from another school this year'), h('p', null, 'They stand as the other school gave them.')),
      mayAdd && !opened && classes.length > 0 && terms.length > 0 && button('Enter a report card', show(card), { id: 'enter-card' })),
      news && h('div.space-below', null, done(news)), opened,
      (rows.length > 0 || !opened) && table({ id: 'outside', empty: classes.length ? 'None. Enter them for a learner who finished a term at another school.' : 'The section has no classes yet. The registrar adds them under School set-up.' }, [
        { label: 'Subject', cell: place }, { label: 'Term', cell: g => termName(g.Term) }, { label: 'Grade', num: true, cell: g => String(g.Grade) },
        { label: 'School', cell: g => [g.School, h('small', null, g.Evidence)] },
        ...(office.me.changes(TYPE) ? [{ label: '', cell: g => h('span.pair', null, linkButton('Change', show(() => correct(g)), { 'aria-label': `Change the grade in ${place(g)}, ${termName(g.Term)}` }), linkButton('Cancel it', show(() => cancel(g)), { 'aria-label': `Cancel the grade in ${place(g)}, ${termName(g.Term)}` })) }] : []),
      ], rows));
    if (news) box.querySelector('.done').focus();
  }

  const card = () => panel('Grades of one term from another school', form({
    fields: [
      { name: 'Term', label: 'Term', type: 'choice', options: terms.map(t => [t.id, t.Name]), required: true },
      about('School', 'Name of the other school'), { ...about('Evidence', 'Where you saw the grades', undefined, 500), type: 'long' },
      ...classes.map(c => gradeBox(c.id, subjectOf(c))),
    ],
    wide: true, action: 'Save the grades', cancel: () => draw(),
    check: typed => classes.some(c => typed[c.id] !== undefined) ? [] : [{ field: classes[0].id, text: 'Type at least one grade.' }],
    async save({ Term, School, Evidence, ...typed }) {
      const changes = new Map(classes.filter(c => typed[c.id] !== undefined).map(c => [c.id, {
        was: '', now: String(typed[c.id]), data: { Class: c.id, Term, Enrolment: enrolment.id, School, Evidence, Grade: typed[c.id], Cancelled: false },
      }]));
      const { saved, problems } = await saveCells({
        type: TYPE, load: async () => (await load()).filter(g => g.Term === Term), nameOf: g => g.Class, valueOf: g => g.Cancelled ? '' : String(g.Grade), changes,
      });
      if (problems.size) throw new Refused(409, [
        { text: 'Correct or empty the boxes marked in red, then press Save again.' }, ...[...problems].map(([field, { text }]) => ({ field, text })),
      ], { title: saved.size ? `${count(saved.size, 'grade')} saved, ${problems.size} not` : 'Not saved' });
      return () => draw(`${count(saved.size, 'grade')} of the ${termName(Term).toLowerCase()} saved.`);
    },
  }), 'Leave a subject empty when the report card has no grade for it. A subject in which the learner has scores here for the same term is refused, since only one of the two can count.');

  const edit = (g, title, { fields = [], action, note, data, news }) => panel(title, form({
    fields, action, cancel: () => draw(),
    async save(typed, key) {
      const now = await open(g.id);
      await change(TYPE, g.id, { ...now.data, ...typed, ...data }, now.tag, key);
      return () => draw(news);
    },
  }), note);

  const correct = g => edit(g, `Change the grade in ${place(g)}, ${termName(g.Term)}`, {
    fields: [gradeBox('Grade', 'Grade', g.Grade, true), about('School', 'Name of the other school', g.School), { ...about('Evidence', 'Where you saw the grades', g.Evidence, 500), type: 'long' }],
    action: 'Save the change', news: 'The change is saved.',
  });
  const cancel = g => edit(g, `Cancel the grade ${g.Grade} in ${place(g)}, ${termName(g.Term)}?`, {
    action: 'Yes, cancel the grade', data: { Cancelled: true }, news: 'The grade is cancelled.', note: 'It stops counting, and the teacher can type scores for this term. It stays on record as cancelled.',
  });

  await draw();
  return box;
}
