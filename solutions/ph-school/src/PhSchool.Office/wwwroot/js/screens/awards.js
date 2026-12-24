import { Refused, get } from '../api.js';
import { saveCells } from '../cells.js';
import { button, done, fill, h, mainButton, message, select, table } from '../dom.js';
import { all, kept } from '../records.js';
import { count, grade } from '../words.js';
import { changed, mayLeave, settled } from '../work.js';

const TYPE = 'award-clearance';
const UNSAVED = 'clearance';

export async function awardsPart(office, { level }) {
  const levels = [...new Set((await kept('section', { SchoolYear: office.year.id })).map(s => s.GradeLevel))].sort((a, b) => a - b);
  if (!levels.length) return h('p.note', null, 'There is no section yet. Add one under School set-up.');
  const open = levels.includes(Number(level)) && level !== undefined ? Number(level) : levels[0];
  const box = h('div', { id: 'awards' });
  await draw(office, open, box);
  const chooser = select(levels.map(l => [String(l), grade(l)]), String(open), { id: 'award-level', onchange: e => { if (mayLeave()) office.go('cards', { part: 'awards', level: e.target.value }); else e.target.value = String(open); } });
  return [h('div.top', null, h('div', null, h('label', { for: 'award-level' }, 'Grade level'), chooser), h('div.actions', null, button('Print', () => window.print()))), box];
}

const named = l => [l.displayName, h('small', null, l.section)];
// Many reasons for one learner are folded, so the list of names stays short.
const told = (reasons, what) => { const list = h('ul.plain', null, reasons.map(t => h('li', null, t))); return reasons.length > 3 ? h('details', null, h('summary', null, `Waits for ${count(reasons.length, what)}`), list) : list; };
const reasonsOf = (id, caption, rows) => rows.length > 0 && table({ id, caption }, [{ label: 'Learner', cell: r => named(r.learner) }, { label: 'Why', cell: r => told(r.reasons, 'thing') }], rows);

async function draw(office, level, box, news) {
  let a;
  try {
    a = await get(`/api/schools/awards?schoolYear=${office.year.StartYear}&gradeLevel=${level}`);
  } catch (problem) {
    if (!(problem instanceof Refused) || problem.status !== 409) throw problem;
    fill(box, message('The awards cannot be worked out', problem.reasons.map(r => r.text)));
    return;
  }
  const everybody = [...a.awardees, ...a.notDecided.map(r => r.learner), ...a.notQualified.map(r => r.learner)];
  const could = new Set(a.couldDiffer.map(l => l.enrolmentId));
  fill(box, h('div.stacked.wider', null,
    h('div', null, news && h('div.space-below', null, done(news)),
      h('p.space-below', { role: 'status', id: 'award-counts' }, `${count(a.learners, 'learner')} looked at: ${count(a.awardees.length, 'award')}, ${a.notDecided.length} not decided yet, ${a.notQualified.length} without.`),
      a.notes.length > 0 && h('div.note', null, a.notes.map(n => h('p', null, n)))),
    a.learners > 0 && h('div', null, table({ id: 'awardees', caption: 'Get the academic award', empty: 'Nobody has the academic award yet.' }, [
      { label: 'Learner', cell: named }, { label: 'About it', cell: l => could.has(l.enrolmentId) && 'Another answer to a rule that is not confirmed could change this.' },
    ], a.awardees), h('p.hint.space-above', null, 'By name, without a rank.')),
    reasonsOf('not-decided', 'Not decided yet', a.notDecided), reasonsOf('not-qualified', 'Without the award', a.notQualified),
    a.learningAreas.length > 0 && table({ id: 'area-awards', caption: 'Highest final grade in each learning area' }, [
      { label: 'Learning area', cell: r => r.learningArea }, { label: 'Grade', num: true, cell: r => r.grade == null ? 'Not yet' : String(r.grade) },
      { label: 'Learner', cell: r => r.awardees.length ? r.awardees.map(l => h('p', null, named(l))) : told(r.reasons, 'final grade') },
    ], a.learningAreas),
    everybody.length > 0 && office.me.reads(TYPE) && await clearance(office, everybody, text => draw(office, level, box, text))));
  if (news) box.querySelector('.done').focus();
}

// Whether each learner has a derogatory record. Nobody has an award decided before somebody answered it.
async function clearance(office, learners, after) {
  const { me } = office;
  const mayWrite = me.creates(TYPE) && me.changes(TYPE);
  const valueOf = c => c.HasDerogatoryRecord ? 'yes' : 'no';
  const load = () => all(TYPE);
  const held = new Map((await load()).map(c => [c.Enrolment, valueOf(c)]));
  const rows = [...learners].sort((a, b) => a.section.localeCompare(b.section) || a.displayName.localeCompare(b.displayName)).map(l => ({ l, id: l.enrolmentId, was: held.get(l.enrolmentId) ?? '', now: held.get(l.enrolmentId) ?? '' }));
  const outcome = h('div', { id: 'outcome' });
  const go = mainButton('', save, { id: 'save-clearance' });
  const showCount = () => {
    const n = rows.filter(r => r.now !== r.was).length;
    go.textContent = n ? `Save ${count(n, 'answer')}` : 'Every answer is saved';
    go.disabled = n === 0;
    if (n) changed(UNSAVED); else settled(UNSAVED);
    for (const r of rows) for (const b of r.node.querySelectorAll('button')) b.setAttribute('aria-pressed', String(b.dataset.answer === r.now));
  };
  const ANSWERS = [['no', 'None'], ['yes', 'Has one']];
  const line = r => r.node = h('li', { 'data-clearance': r.id }, h('span.name', null, r.l.displayName, h('small', null, r.l.section)),
    mayWrite ? h('div.mark', { role: 'group', 'aria-label': r.l.displayName }, ANSWERS.map(([answer, text]) => h('button', { type: 'button', class: answer === 'yes' ? 'a' : null, 'data-answer': answer, onclick: () => { r.now = r.now === answer ? r.was : answer; showCount(); } }, text)))
      : h('span', null, ANSWERS.find(x => x[0] === r.now)?.[1] ?? 'Not answered'));
  async function save() {
    go.disabled = true;
    let news;
    try {
      const { saved, problems } = await saveCells({
        type: TYPE, load, nameOf: c => c.Enrolment, valueOf, say: c => valueOf(c) === 'yes' ? '"Has one"' : '"None"',
        changes: new Map(rows.filter(r => r.now !== r.was).map(r => [r.id, { was: r.was, now: r.now, data: { Enrolment: r.id, HasDerogatoryRecord: r.now === 'yes' } }])),
      });
      for (const r of rows) if (saved.has(r.id)) r.was = saved.get(r.id); else if (problems.get(r.id)?.was !== undefined) r.was = problems.get(r.id).was;
      if (!problems.size) { settled(UNSAVED); await after(`${count(saved.size, 'answer')} saved.`); return; }
      news = message(`${saved.size ? `${count(saved.size, 'answer')} saved. ` : ''}${problems.size} not saved`, [...problems].map(([id, p]) => `${rows.find(r => r.id === id).l.displayName}: ${p.text}`));
    } catch (problem) {
      if (!problem.reasons) throw problem;
      news = message('Nobody can tell yet whether these are saved. Press Save again', problem.reasons.map(r => r.text));
    }
    fill(outcome, news);
    showCount();
    news.focus();
  }
  const list = h('ul.roll', null, rows.map(line));
  showCount();
  return h('section', { id: 'clearance' }, h('h3', null, 'Derogatory record this school year'),
    h('p.space-below', null, 'An award is decided only when this is answered.', !mayWrite && ' The principal answers it.'),
    mayWrite && h('p.actions.space-below', null, button('The others have none', () => { for (const r of rows) r.now ||= 'no'; showCount(); }, { id: 'rest-none' })),
    list, outcome, mayWrite && h('div.actions.bar-below', null, go));
}
