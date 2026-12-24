import { saveCells } from '../cells.js';
import { done, fill, h, mainButton, message, select } from '../dom.js';
import { all } from '../records.js';
import { count, statusWords } from '../words.js';
import { changed, settled } from '../work.js';

const UNSAVED = 'ratings';
const NOT_BACK = 'A rating cannot be taken back. Type the right one.';

// Whether this grade level has ratings in place of numbers. Only the server knows it.
export const hasRatings = page => {
  const answer = page.sheet?.answer;
  return answer?.ratings !== undefined ? Boolean(answer.ratings) : Boolean(answer?.learners.some(l => l.grades.some(g => g.rating || g.reasons.some(r => r.includes('graded with descriptors')))));
};

const spelled = (code, narrative) => code ? `${code}|${narrative}` : '';

/*
 * The ratings of one term, and with the last term also the ones for the whole year. Two lists of entries
 * stand behind it, each saved by itself.
 */
export async function ratingsPart(page) {
  const { cls, term, terms } = page;
  const isLast = term === terms.at(-1);
  const termOnly = () => all('learning-rating', { Class: cls.id, Term: term.id });
  const wholeYear = () => all('year-end-rating', { Class: cls.id });
  const [given, year] = await Promise.all([termOnly(), isLast ? wholeYear() : []]);
  const came = page.cameWithGrade();
  const mayWrite = page.mayWrite && page.office.me.creates('learning-rating') && !page.isLocked();
  const codes = page.sheet?.answer?.ratings;
  const outcome = h('div', { id: 'outcome' });
  const go = mainButton('', save, { id: 'save-ratings' });

  const rows = page.learners.map(l => {
    const own = given.find(r => r.Enrolment === l.enrolmentId);
    const end = year.find(r => r.Enrolment === l.enrolmentId);
    return { l, code: own?.Code ?? '', narrative: own?.Narrative ?? '', end: end?.Code ?? '', was: spelled(own?.Code, own?.Narrative ?? ''), wasEnd: end?.Code ?? '', open: mayWrite && l.status !== 'Moved', came: came.has(l.enrolmentId) };
  });
  const now = r => spelled(r.code.trim(), r.narrative.trim());
  const termDiffers = r => r.open && !r.came && (now(r) !== r.was || (!r.code.trim() && r.narrative.trim() !== ''));
  const yearDiffers = r => r.open && isLast && r.end.trim() !== r.wasEnd;

  const showCount = () => {
    const n = rows.filter(termDiffers).length + rows.filter(yearDiffers).length;
    go.textContent = n ? `Save ${count(n, 'rating')}` : 'Every rating is saved';
    go.disabled = n === 0;
    if (n) changed(UNSAVED); else settled(UNSAVED);
  };
  const mark = (box, text) => { box.title = text ?? ''; if (text) box.setAttribute('aria-invalid', 'true'); else box.removeAttribute('aria-invalid'); };
  const typed = (r, field) => e => { r[field] = e.target.value; mark(e.target, null); showCount(); };
  const codeBox = (r, field, label) => {
    const props = { 'aria-label': `${label} of ${r.l.displayName}`, 'data-rating': field, oninput: typed(r, field) };
    return r[`${field}Box`] = codes ? select([['', 'Choose'], ...codes.map(c => [c.code, `${c.code}, ${c.words}`])], r[field], props)
      : h('input', { ...props, value: r[field], maxlength: 10, autocomplete: 'off', size: 6 });
  };

  const line = r => h('li.rated', { 'data-enrolment': r.l.enrolmentId },
    h('span.name', null, r.l.displayName, r.l.status !== 'Enrolled' && h('small', null, statusWords(r.l.status)), r.came && h('small', null, 'Came with a rating')),
    !r.open ? h('div', null, h('b', null, r.code || 'No rating yet'), r.narrative && h('p', null, r.narrative), isLast && h('p', null, `For the whole year: ${r.end || 'no rating yet'}`))
      : h('div.rating', null,
        !r.came && [h('label', null, 'Rating', codeBox(r, 'code', 'Rating')),
          h('label.words', null, h('span', null, 'What the learner can do ', h('span.optional', null, '(if any)')), h('textarea', { value: r.narrative, maxlength: 1000, 'aria-label': `What ${r.l.displayName} can do`, oninput: typed(r, 'narrative') }))],
        isLast && h('label', null, 'For the whole year', codeBox(r, 'end', 'Rating for the whole year'))));

  async function saveOne(type, load, valueOf, changing, box, cellOf, keep) {
    const missing = changing.filter(r => !cellOf(r).now);
    const { saved, problems } = await saveCells({ type, load, nameOf: r => r.Enrolment, valueOf, say: r => r.Code, changes: new Map(changing.filter(r => cellOf(r).now).map(r => [r.l.enrolmentId, cellOf(r)])) });
    for (const r of changing) if (saved.has(r.l.enrolmentId)) r[keep] = saved.get(r.l.enrolmentId);
    const wrong = [...problems].map(([id, p]) => { const r = changing.find(x => x.l.enrolmentId === id); if (p.was !== undefined) r[keep] = p.was; return [r, p.text]; });
    wrong.push(...missing.map(r => [r, r[keep] ? NOT_BACK : 'Type the rating too. What the learner can do is saved with it.']));
    for (const [r, text] of wrong) mark(r[box], text);
    return { n: saved.size, wrong: wrong.map(([r, text]) => ({ text: `${r.l.displayName}: ${text}`, box: r[box] })) };
  }

  async function save() {
    go.disabled = true;
    let news;
    let first = null;
    try {
      const Class = cls.id;
      const parts = [await saveOne('learning-rating', termOnly, r => spelled(r.Code, r.Narrative ?? ''), rows.filter(termDiffers), 'codeBox',
        r => ({ was: r.was, now: now(r), data: { Class, Term: term.id, Enrolment: r.l.enrolmentId, Code: r.code.trim(), Narrative: r.narrative.trim() || undefined } }), 'was')];
      if (isLast) parts.push(await saveOne('year-end-rating', wholeYear, r => r.Code, rows.filter(yearDiffers), 'endBox',
        r => ({ was: r.wasEnd, now: r.end.trim(), data: { Class, Enrolment: r.l.enrolmentId, Code: r.end.trim() } }), 'wasEnd'));
      const wrong = parts.flatMap(p => p.wrong);
      const n = parts.reduce((sum, p) => sum + p.n, 0);
      first = wrong[0]?.box;
      news = wrong.length ? message(`${n ? `${count(n, 'rating')} saved. ` : ''}${count(wrong.length, 'rating')} not saved`, wrong.map(w => w.text)) : done(`${count(n, 'rating')} saved.`);
      if (n) page.sheet = null;
    } catch (problem) {
      if (!problem.reasons) throw problem;
      news = message('Nobody can tell yet whether these ratings are saved. Press Save again', problem.reasons.map(r => r.text));
    }
    fill(outcome, news);
    showCount();
    (first ?? news).focus();
  }

  showCount();
  return h('div', { id: 'ratings' },
    page.isLocked() && page.mayWrite && h('p.note.space-below', { id: 'locked' }, `The ${term.Name.toLowerCase()} is locked for this class, so its ratings cannot change. The principal can open it again.`),
    h('p.space-below', null, 'This grade level has ratings and no numbers.', mayWrite && !codes && ' Type the short code of each rating. When a code is not one of this grade level, the answer names the ones that are.'),
    page.learners.length ? h('ul.roll', null, rows.map(line)) : h('p.hint', null, 'Nobody is enrolled in this section yet.'),
    outcome, mayWrite && h('div.actions.bar-below', null, go));
}
