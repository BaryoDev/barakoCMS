import { Refused, get } from '../api.js';
import { saveCells } from '../cells.js';
import { button, done, fill, h, linkButton, table } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { all, change, enrolmentsOf, kept, open } from '../records.js';
import { byName, count, sectionName } from '../words.js';

const TYPE = 'outside-grade';
const HINTS = { School: 'As it is written on the report card.', Evidence: 'Such as: report card of the other school, seen by the registrar.' };
const about = (field, label, value, max) => ({ name: field, label, value, max, required: true, hint: HINTS[field] });
const givenIn = g => String(g.Code ?? g.Grade);

// Whether the grade level has ratings, or null for numbers. Without an answer the server says it when saving.
async function ratingsOf(classes, terms) {
  if (!classes.length || !terms.length) return null;
  try {
    return (await get(`/api/schools/classes/${classes[0].id}/grades?termId=${terms[0].id}`)).ratings;
  } catch (problem) {
    if (problem instanceof Refused) return null;
    throw problem;
  }
}

// What a grade can be for: the subjects of the learner's section, and the terms of the year.
async function yearOf(office, enrolment) {
  const inYear = { SchoolYear: office.year.id };
  const [every, subjects, terms, sections] = await Promise.all([kept('class'), kept('subject'), kept('school-term', inYear), kept('section', inYear)]);
  const subjectOf = c => subjects.find(s => s.id === c?.Subject)?.Name ?? 'Unknown subject';
  const classes = every.filter(c => c.Section === enrolment.Section).sort((a, b) => byName(subjectOf(a), subjectOf(b)));
  return {
    subjectOf, classes, terms: [...terms].sort((a, b) => a.Number - b.Number), ratings: await ratingsOf(classes, terms),
    // A class of the section the learner was in before is named with it.
    placeOf: id => { const c = every.find(x => x.id === id); return c?.Section === enrolment.Section ? subjectOf(c) : `${subjectOf(c)}, ${sectionName(sections.find(s => s.id === c?.Section))}`; },
  };
}

// The term grades a learner brings from another school, typed from one report card at a time.
export async function outsideGrades(office, learner) {
  const box = h('section', { id: 'outside-grades' });
  const enrolment = (await enrolmentsOf(learner, office.year.id)).find(e => ['Enrolled', 'Completed'].includes(e.state));
  if (!enrolment?.Section) return null;
  const load = () => all(TYPE, { Enrolment: enrolment.id });
  const mayAdd = office.me.creates(TYPE) && enrolment.state === 'Enrolled';
  // Most learners have none, so the subjects and terms are read when they are needed.
  let year = null;
  const readYear = async () => { year ??= await yearOf(office, enrolment); };
  const place = g => year.placeOf(g.Class);
  const gradeBox = (name, label, value, required) => year.ratings
    ? { name, label, value, required, type: 'choice', options: year.ratings.map(r => [r.code, `${r.code}, ${r.words}`]) } : { name, label, value, required, type: 'whole' };
  // One of the two is left out of what is sent, so a correction also turns a number into a rating.
  const asGiven = value => year.ratings ? { Code: value, Grade: undefined } : { Grade: value, Code: undefined };
  const termName = id => year.terms.find(t => t.id === id)?.Name ?? 'Another term';

  async function draw(news, opened) {
    const rows = (await load()).filter(g => !g.Cancelled);
    if (rows.length) await readYear();
    const turn = g => year.terms.findIndex(t => t.id === g.Term);
    rows.sort((a, b) => turn(a) - turn(b) || byName(place(a), place(b)));
    if (!rows.length && !mayAdd) { fill(box); return; }
    const show = node => async () => { await readYear(); await draw(null, node()); box.querySelector('.panel input,.panel select,.panel button')?.focus(); };
    fill(box, h('div.top', null, h('div', null, h('h3', null, 'Grades from another school this year'), h('p', null, 'They stand as the other school gave them.')),
      mayAdd && !opened && button('Enter a report card', show(card), { id: 'enter-card' })),
      news && h('div.space-below', null, done(news)), opened,
      (rows.length > 0 || !opened) && table({ id: 'outside', empty: 'None. Enter them for a learner who finished a term at another school.' }, [
        { label: 'Subject', cell: place }, { label: 'Term', cell: g => termName(g.Term) }, { label: 'Grade', num: true, cell: givenIn },
        { label: 'School', cell: g => [g.School, h('small', null, g.Evidence)] },
        ...(office.me.changes(TYPE) ? [{ label: '', cell: g => h('span.pair', null, linkButton('Change', show(() => correct(g)), { 'aria-label': `Change the grade in ${place(g)}, ${termName(g.Term)}` }), linkButton('Cancel it', show(() => cancel(g)), { 'aria-label': `Cancel the grade in ${place(g)}, ${termName(g.Term)}` })) }] : []),
      ], rows));
    if (news) box.querySelector('.done').focus();
  }

  const card = () => !year.classes.length || !year.terms.length ? panel('Grades of one term from another school', null, 'The school year needs its terms, and the section its classes, before grades can be entered. They are under School set-up.')
    : panel('Grades of one term from another school', form({
    fields: [
      { name: 'Term', label: 'Term', type: 'choice', options: year.terms.map(t => [t.id, t.Name]), required: true },
      about('School', 'Name of the other school'), { ...about('Evidence', 'Where you saw the grades', undefined, 500), type: 'long' },
      ...year.classes.map(c => gradeBox(c.id, year.subjectOf(c))),
    ],
    wide: true, action: 'Save the grades', cancel: () => draw(),
    check: typed => year.classes.some(c => typed[c.id] !== undefined) ? [] : [{ field: year.classes[0].id, text: 'Type at least one grade.' }],
    async save({ Term, School, Evidence, ...typed }) {
      const changes = new Map(year.classes.filter(c => typed[c.id] !== undefined).map(c => [c.id, {
        was: '', now: String(typed[c.id]), data: { Class: c.id, Term, Enrolment: enrolment.id, School, Evidence, ...asGiven(typed[c.id]), Cancelled: false },
      }]));
      const { saved, problems } = await saveCells({
        type: TYPE, load: async () => (await load()).filter(g => g.Term === Term), nameOf: g => g.Class, valueOf: g => g.Cancelled ? '' : givenIn(g), changes,
      });
      if (problems.size) throw new Refused(409, [
        { text: 'Correct or empty the boxes marked in red, then press Save again.' }, ...[...problems].map(([field, { text }]) => ({ field, text })),
      ], { title: saved.size ? `${count(saved.size, 'grade')} saved, ${problems.size} not` : 'Not saved' });
      return () => draw(`${count(saved.size, 'grade')} of the ${termName(Term).toLowerCase()} saved.`);
    },
  }), 'Leave a subject empty when the report card has no grade for it. A subject in which the learner has scores or a rating here for the same term is refused, since only one of the two can count.');

  const edit = (g, title, { fields = [], action, note, data, news }) => panel(title, form({
    fields, action, cancel: () => draw(),
    async save({ Given, ...typed }, key) {
      const now = await open(g.id);
      await change(TYPE, g.id, { ...now.data, ...typed, ...(Given !== undefined && asGiven(Given)), ...data }, now.tag, key);
      return () => draw(news);
    },
  }), note);

  const correct = g => edit(g, `Change the grade in ${place(g)}, ${termName(g.Term)}`, {
    fields: [gradeBox('Given', 'Grade', year.ratings ? g.Code : g.Grade, true), about('School', 'Name of the other school', g.School), { ...about('Evidence', 'Where you saw the grades', g.Evidence, 500), type: 'long' }],
    action: 'Save the change', news: 'The change is saved.',
  });
  const cancel = g => edit(g, `Cancel the grade ${givenIn(g)} in ${place(g)}, ${termName(g.Term)}?`, {
    action: 'Yes, cancel the grade', data: { Cancelled: true }, news: 'The grade is cancelled.', note: 'It stops counting, and the teacher can type what this school gives for the term. It stays on record as cancelled.',
  });

  await draw();
  return box;
}
