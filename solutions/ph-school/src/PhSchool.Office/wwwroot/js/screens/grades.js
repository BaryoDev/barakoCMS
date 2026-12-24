import { Refused, post } from '../api.js';
import { button, fill, h, linkButton, message, table } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { all, change, create, open, staffMember } from '../records.js';
import { hasRatings } from './ratings.js';
import { capital, count, dayOf, shortDate, spaced, statusWords, theTerm } from '../words.js';

const recordsOf = page => hasRatings(page) ? 'ratings' : 'scores';
const isMissing = l => l.status !== 'Moved' && l.grade.state !== 'Given' && !l.grade.rating;
const shownGrade = g => g.rating ? g.rating.code : g.grade == null ? 'None yet' : String(g.grade);
const names = (learners, most = 8) => `${learners.slice(0, most).map(l => l.displayName).join('; ')}${learners.length > most ? `; and ${learners.length - most} more` : ''}`;

export async function gradesPart(page) {
  const { sheet, term, office, cls } = page;
  if (sheet.problem) return message('The grades cannot be worked out', sheet.problem.reasons.map(r => r.text));
  const state = sheet.answer.terms.find(t => t.termId === term.id);
  if (!state) return h('p.note', null, 'This term is not in the grades of this class.');
  // A learner who moved away before anything was recorded here has nothing to show.
  const rows = sheet.answer.learners.map(l => ({ ...l, grade: l.grades.find(g => g.term === state.term), earlier: l.earlier.filter(e => e.term === state.term) }))
    .filter(l => l.grade && !(l.status === 'Moved' && l.grade.state !== 'Given' && !l.grade.rating && !l.grade.steps));
  const working = h('div', { id: 'grade-work' });
  const who = office.me.can('read_staff_list') && state.by ? (await staffMember(state.by))?.displayName : null;
  return h('div', { id: 'grades' }, lockBar(page, state, rows, working, who), working, behind(sheet.answer, rows),
    table({ id: 'term-grades', caption: `${hasRatings(page) ? 'Ratings' : 'Grades'} of ${theTerm(term)}`, empty: 'Nobody is enrolled in this section yet.' }, [
      { label: 'Learner', cell: l => [l.displayName, l.status !== 'Enrolled' && h('small', null, `${statusWords(l.status)}${l.leftOn ? `, ${shortDate(l.leftOn)}` : ''}`)] },
      { label: hasRatings(page) ? 'Rating' : 'Grade', cell: l => h('b', { 'data-grade': l.enrolmentId, class: `grade ${l.grade.state}` }, shownGrade(l.grade)) },
      { label: 'About it', cell: l => about(page, l, working) },
    ], rows),
    cls.PartOf && sheet.answer.partOf && h('p.hint.space-above', null, `This is one part of ${sheet.answer.partOf}.`));
}

function lockBar(page, state, rows, working, who) {
  const { me } = page.office;
  const when = theTerm(page.term);
  const by = [state.at && `on ${shortDate(dayOf(state.at))}`, who && `by ${who}`].filter(Boolean).join(' ');
  const mayLock = !state.locked && me.creates('term-lock') && (page.mayWrite || me.can('lock_any_term'));
  const mayOpen = state.locked && me.can('reopen_term');
  return h('div.lock.space-below', { 'data-locked': String(state.locked) },
    h('p', null, state.locked ? [h('b', null, `${capital(when)} is locked`), by && ` ${by}`, '. Nothing in it can change.']
      : [h('b', null, `${capital(when)} is open.`), hasRatings(page) ? ' Its ratings can change until it is locked.' : ' Grades follow the scores until it is locked.', state.reason && h('small', null, `Opened again ${by}: ${state.reason}`)]),
    mayLock && button(`Lock ${when}`, () => ask(working, lockForm(page, rows, working)), { id: 'lock' }),
    mayOpen && button('Open it again', () => ask(working, reopenForm(page, working)), { id: 'reopen' }));
}

function ask(working, node) {
  fill(working, node);
  (node.querySelector('textarea,select') ?? node).focus();
}

const stepPath = (page, step) => `/api/schools/classes/${page.cls.id}/terms/${page.term.id}/${step}`;

function lockForm(page, rows, working) {
  const missing = rows.filter(isMissing);
  const when = theTerm(page.term);
  const node = form({
    fields: [], action: `Yes, lock ${when}`, cancel: () => fill(working),
    async save(values, key) {
      const { withoutGrade } = await post(stepPath(page, 'lock'), undefined, key);
      page.sheet = null;
      return () => page.draw(`${capital(when)} is locked. ${withoutGrade ? `${count(withoutGrade, 'learner')} ${withoutGrade === 1 ? 'has' : 'have'} no grade in it.` : 'Every learner has a grade in it.'}`);
    },
  });
  return panel(`Lock ${when} of ${page.cls.subject}?`, h('div.stacked', null,
    h('p', null, 'After this nobody can change a score, an item or a grade of this term here. Only the principal can open it again, with a reason.'),
    missing.length ? h('div.note.bad', { id: 'missing' }, h('p', null, h('b', null, `${count(missing.length, 'learner')} of ${rows.filter(l => l.status !== 'Moved').length} ${missing.length === 1 ? 'has' : 'have'} no grade yet.`)), h('p', null, names(missing)))
      : h('p', { id: 'missing' }, `All ${rows.filter(l => l.status !== 'Moved').length} learners have a grade.`),
    node));
}

function reopenForm(page, working) {
  const when = theTerm(page.term);
  return panel(`Open ${when} again?`, form({
    fields: [{ name: 'reason', label: 'Why', type: 'long', max: 500, required: true, hint: 'It is kept with your name and the day.' }],
    action: `Open ${when} again`, cancel: () => fill(working),
    async save({ reason }, key) {
      await post(stepPath(page, 'reopening'), { reason }, key);
      page.sheet = null;
      return () => page.draw(`${capital(when)} is open again. Its teacher can change scores until it is locked.`);
    },
  }));
}

// What stands behind all these grades: what the school did not say, and rules nobody could confirm.
function behind(answer, rows) {
  const open = new Map(rows.flatMap(l => l.grade.assumptions).map(a => [a.key, a.question]));
  const warnings = new Map();
  for (const text of rows.flatMap(l => l.grade.warnings)) warnings.set(text, (warnings.get(text) ?? 0) + 1);
  const given = rows.filter(l => l.grade.steps).length;
  return [
    answer.notes.length + warnings.size > 0 && h('div.note.space-below', { id: 'grade-notes' }, h('p', null, h('b', null, 'Please check')),
      h('ul.plain', null, answer.notes.map(n => h('li', null, n)), [...warnings].map(([text, n]) => h('li', null, text, n < given && ` (${count(n, 'learner')})`)))),
    open.size > 0 && h('details.space-below', { id: 'not-confirmed' }, h('summary', null, `Not confirmed yet: ${count(open.size, 'rule')} behind these grades`),
      h('p', null, 'No official text that answers these was found. The most likely answer is used, or the one the principal set for the school year. Where another answer gives another grade, it is said at the learner.'),
      h('ul.plain', null, [...open.values()].map(q => h('li', null, q)))),
  ];
}

function about(page, l, working) {
  const g = l.grade;
  const lines = [
    g.descriptor, g.rating?.narrative,
    g.fromSchool && `Brought from ${g.fromSchool}, as that school gave it.`,
    g.broughtFrom && `Brought from ${g.broughtFrom.section}, the section before${g.broughtFrom.leftOn ? `, left on ${shortDate(g.broughtFrom.leftOn)}` : ''}. It was locked there and cannot change here.`,
    g.lowestGradeUsed && 'The lowest grade that is given was used.',
    g.decision && `The principal decided: ${(DECIDED[g.decision.choice] ?? spaced(g.decision.choice)).replaceAll('scores', recordsOf(page))}. ${g.decision.reason}`,
  ].filter(Boolean);
  const question = key => g.assumptions.find(a => a.key === key)?.question;
  return [
    lines.map(text => h('p', null, text)),
    g.changedAfterLock && h('p.note', { 'data-after-lock': l.enrolmentId }, g.changedAfterLock),
    g.reasons.length > 0 && !g.rating && h('ul.plain', { 'data-reasons': l.enrolmentId }, g.reasons.map(r => h('li', null, r))),
    g.open.map(o => h('p.hint', null, `Not confirmed: ${question(o.key) ?? ''} With "${o.ifTheAnswerIs}" the grade is ${o.grade}${o.passed == null ? '' : o.passed ? ', which passes' : ', which does not pass'}.`)),
    g.needsDecision && page.office.me.creates('moved-term-decision') && linkButton(`Decide which ${recordsOf(page)} count`, () => decide(page, l, working), { 'data-decide': l.enrolmentId }),
    g.decision && !page.isLocked() && l.status !== 'Moved' && page.office.me.changes('moved-term-decision') && linkButton('Change the decision', () => decide(page, l, working), { 'data-decide': l.enrolmentId }),
    g.steps && h('details', { 'data-steps': l.enrolmentId }, h('summary', null, g.grade == null ? 'What is there so far' : 'How it was worked out'), steps(g)),
    l.earlier.map(earlierScores),
  ];
}

const PARTS = { WrittenWorks: 'Written works', PerformanceTasks: 'Performance tasks', Examinations: 'Examinations' };
const outOf = (raw, highest) => raw == null ? '' : `${raw} of ${highest}`;
const percent = n => n == null ? '' : `${n}%`;

function steps({ steps: s, grade, lowestGradeUsed }) {
  const row = (name, cells, part) => h('tr', { class: part ? 'part' : null }, h('th', { scope: 'row' }, name), cells.map(c => h('td.num', null, c)));
  const last = (name, value) => value != null && h('tr', null, h('th', { scope: 'row', colspan: 4 }, name), h('td.num', null, String(value)));
  return h('div.scroll', null, h('table.steps', null,
    h('thead', null, h('tr', null, ['Part', 'Score', 'Percent', 'Weight', 'Adds'].map((t, i) => h('th', { scope: 'col', class: i ? 'num' : null }, t)))),
    h('tbody', null, s.components.flatMap(c => [
      row(PARTS[c.component] ?? spaced(c.component), [outOf(c.rawTotal, c.highestTotal), percent(c.percentage), `${c.weight}%`, c.weightedScore ?? '']),
      ...c.parts.map(p => row(p.name, [outOf(p.rawTotal, p.highestTotal), percent(p.percentage), `${p.percent}% of it`, ''], true)),
    ])),
    h('tfoot', null, last('Added together', s.initialGrade), s.transmuted && last('From the table that turns it into a grade', s.beforeLowestGrade), !s.transmuted && last('As a whole number', s.beforeLowestGrade),
      lowestGradeUsed && last('Lowest grade that is given', grade))));
}

const earlierScores = e => h('details', null, h('summary', null, `${e.rating ? 'Rating' : 'Scores'} in ${e.class.section}, the section before`),
  h('p.hint', null, `${e.class.learningArea}${e.class.leftOn ? `, until ${shortDate(e.class.leftOn)}` : ''}. ${e.locked ? 'The term is locked there.' : 'The term is not locked there.'}${e.grade == null ? '' : ` By themselves they give ${e.grade}.`} They cannot be changed here.`),
  e.rating && h('p', null, h('b', null, e.rating.code), e.rating.narrative && `: ${e.rating.narrative}`),
  e.scores.length > 0 && h('ul.plain', null, e.scores.map(s => h('li', null, `${s.title}, ${shortDate(s.givenOn)}: ${s.excused ? 'excused' : s.points == null ? 'no score' : `${s.points} of ${s.highestPossibleScore}`}`))));

const DECIDED = { 'this-section': 'only the scores of this section count', 'earlier-section': 'only the scores of the section before count', 'both-sections': 'the scores of both sections count together', 'not-counted': 'it does not count' };

async function decide(page, l, working) {
  try {
    const kept = l.grade.decision && (await all('moved-term-decision', { Class: page.cls.id, Term: page.term.id, Enrolment: l.enrolmentId }))[0];
    ask(working, decision(page, l, working, kept && { ...await open(kept.id), id: kept.id }));
  } catch (problem) {
    if (!(problem instanceof Refused)) throw problem;
    ask(working, message('The decision could not be opened', problem.reasons.map(r => r.text)));
  }
}

// `made` is the decision that stands. The one before stays in the history of the entry.
function decision(page, l, working, made) {
  const records = recordsOf(page);
  const before = [...new Map(l.earlier.map(e => [e.class.classId, e.class.section]))];
  const options = [['this-section', `Only the ${records} of this section`], ...(hasRatings(page) ? [] : [['both-sections', 'The scores of both sections together']]), ...before.map(([id, section]) => [`earlier-section ${id}`, `Only the ${records} of ${section}`])];
  const value = made && [made.data.Choice, made.data.FromClass].filter(Boolean).join(' ');
  return panel(made ? `Change the decision for ${l.displayName}` : `Which ${records} count for ${l.displayName}?`, form({
    fields: [{ name: 'choice', label: 'What counts', type: 'choice', options, value, required: true }, { name: 'reason', label: made ? 'Why it changes' : 'Why', type: 'long', max: 500, required: true }],
    action: made ? 'Save the new decision' : 'Save the decision', cancel: () => fill(working),
    async save({ choice, reason }, key) {
      const [Choice, FromClass] = choice.split(' ');
      const said = { Class: page.cls.id, Term: page.term.id, Enrolment: l.enrolmentId, Choice, FromClass, Reason: reason };
      if (made) await change('moved-term-decision', made.id, said, made.tag, key); else await create('moved-term-decision', said, key);
      page.sheet = null;
      return () => page.draw(made ? 'The new decision is saved.' : 'The decision is saved.');
    },
  }), made ? `The reason until now: ${made.data.Reason}` : `The learner changed section before this term was locked, and there are ${records} from before.`);
}
