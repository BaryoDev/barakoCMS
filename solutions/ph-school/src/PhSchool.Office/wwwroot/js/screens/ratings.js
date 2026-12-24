import { saveCells } from '../cells.js';
import { askWhy, standing } from '../clearing.js';
import { done, fill, h, mainButton, message, select } from '../dom.js';
import { classRecords } from '../records.js';
import { capital, count, statusWords, theTerm } from '../words.js';
import { changed, settled } from '../work.js';

const UNSAVED = 'ratings';

// Whether this grade level has ratings in place of numbers. Only the server knows it.
export const hasRatings = page => Boolean(page.sheet?.answer?.ratings);

const spelled = (code, narrative) => code ? `${code}|${narrative}` : '';
const parted = value => { const [code, ...narrative] = value.split('|'); return [code, narrative.join('|')]; };

/*
 * The ratings of one term, and with the last term also the ones for the whole year. Two lists of entries
 * stand behind it, each saved by itself.
 */
export async function ratingsPart(page) {
  const { cls, term, terms } = page;
  const isLast = term === terms.at(-1);
  const read = () => classRecords(cls.id, term.id);
  const nameOf = r => r.enrolmentId;
  const entered = await read();
  const [given, year] = [entered.ratings, entered.yearEndRatings].map(standing);
  const came = page.cameWithGrade();
  // The section a learner left can still correct a rating of a term they were there in.
  const wasHere = l => l.status !== 'Moved' || term.StartsOn < l.leftOn;
  const cameWith = l => page.sheet.answer.learners.find(x => x.enrolmentId === l.enrolmentId)?.grades.find(g => g.term === term.Number)?.rating?.code;
  const mayWrite = page.mayWrite && page.office.me.creates('learning-rating') && !page.isLocked();
  const codes = page.sheet.answer.ratings;
  const wordsOf = code => code && `${code}, ${codes.find(c => c.code === code)?.words ?? ''}`;
  const outcome = h('div', { id: 'outcome' });
  const go = mainButton('', save, { id: 'save-ratings' });

  const rows = page.learners.map(l => {
    const own = given.find(r => nameOf(r) === l.enrolmentId);
    const end = year.find(r => nameOf(r) === l.enrolmentId);
    return { l, code: own?.code ?? '', narrative: own?.narrative ?? '', end: end?.code ?? '', was: spelled(own?.code, own?.narrative ?? ''), wasEnd: end?.code ?? '', open: mayWrite && wasHere(l), came: came.has(l.enrolmentId) };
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
    return r[`${field}Box`] = select([['', 'None yet'], ...codes.map(c => [c.code, `${c.code}, ${c.words}`])], r[field], props);
  };

  const line = r => h('li.rated', { 'data-enrolment': r.l.enrolmentId },
    h('span.name', null, r.l.displayName, r.l.status !== 'Enrolled' && h('small', null, statusWords(r.l.status)), r.came && h('small', null, 'Came with a rating', cameWith(r.l) && [': ', h('b', null, wordsOf(cameWith(r.l)))])),
    !r.open ? h('div', null, !r.came && h('b', null, wordsOf(r.code) || 'No rating yet'), r.narrative && h('p', null, r.narrative), isLast && h('p', null, `For the whole year: ${wordsOf(r.end) || 'no rating yet'}`))
      : h('div.rating', null,
        !r.came && [h('label', null, 'Rating', codeBox(r, 'code', 'Rating')),
          h('label.words', null, h('span', null, 'What the learner can do ', h('span.optional', null, '(if any)')), r.narrativeBox = h('textarea', { value: r.narrative, maxlength: 1000, 'aria-label': `What ${r.l.displayName} can do`, oninput: typed(r, 'narrative') }))],
        isLast && h('label', null, 'For the whole year', codeBox(r, 'end', 'Rating for the whole year'))));

  // The two lists of entries behind the boxes, each with what one row of it holds.
  const Class = cls.id;
  const LISTS = [
    { type: 'learning-rating', path: 'ratings', of: answer => answer.ratings, box: 'codeBox', keep: 'was', differs: termDiffers, valueOf: r => r.cleared ? '' : spelled(r.code, r.narrative ?? ''), nowOf: now,
      where: r => ({ Class, Term: term.id, Enrolment: r.l.enrolmentId }), more: r => ({ Code: r.code.trim(), Narrative: r.narrative.trim() || undefined }), empty: r => { r.code = r.narrative = ''; }, back: r => { [r.code, r.narrative] = parted(r.was); } },
    ...(isLast ? [{ type: 'year-end-rating', path: 'year-end-ratings', of: answer => answer.yearEndRatings, box: 'endBox', keep: 'wasEnd', differs: yearDiffers, valueOf: r => r.cleared ? '' : r.code, nowOf: r => r.end.trim(),
      where: r => ({ Class, Enrolment: r.l.enrolmentId }), more: r => ({ Code: r.end.trim() }), empty: r => { r.end = ''; }, back: r => { r.end = r.wasEnd; } }] : []),
  ];
  const show = r => { for (const [box, field] of [['codeBox', 'code'], ['narrativeBox', 'narrative'], ['endBox', 'end']]) if (r[box]) r[box].value = r[field]; };
  const rowOf = id => rows.find(r => r.l.enrolmentId === id);
  // What the server holds for a row, after somebody else changed it.
  const learn = (list, problems) => { for (const [id, { was }] of problems) if (was !== undefined) rowOf(id)[list.keep] = was; };

  async function saveOne(list, there) {
    const changing = rows.filter(list.differs);
    const typed = changing.filter(list.nowOf);
    const { saved, problems } = await saveCells({
      type: list.type, load: () => list.of(there), nameOf, valueOf: list.valueOf, say: r => r.code,
      changes: new Map(typed.map(r => [r.l.enrolmentId, { was: r[list.keep], now: list.nowOf(r), data: { ...list.where(r), ...list.more(r) } }])),
    });
    for (const [id, value] of saved) rowOf(id)[list.keep] = value;
    learn(list, problems);
    const wrong = [...[...problems].map(([id, p]) => [rowOf(id), p.text]), ...changing.filter(r => !list.nowOf(r) && !r[list.keep]).map(r => [r, 'Choose the rating too. What the learner can do is saved with it.'])];
    for (const [r, text] of wrong) mark(r[list.box], text);
    return { list, n: saved.size, emptied: changing.filter(r => !list.nowOf(r) && r[list.keep]), wrong: wrong.map(([r, text]) => ({ text: `${r.l.displayName}: ${text}`, box: r[list.box] })) };
  }

  const told = (n, wrong, did) => wrong.length ? message(`${n ? `${count(n, 'rating')} ${did}. ` : ''}${count(wrong.length, 'rating')} not ${did}`, wrong) : done(`${count(n, 'rating')} ${did}.`);

  async function save() {
    go.disabled = true;
    let news = null;
    let first = null;
    let emptied = [];
    try {
      const answers = [];
      const there = await read();
      for (const list of LISTS) answers.push(await saveOne(list, there));
      const wrong = answers.flatMap(a => a.wrong);
      const n = answers.reduce((sum, a) => sum + a.n, 0);
      emptied = answers.filter(a => a.emptied.length);
      first = wrong[0]?.box;
      if (n || wrong.length) news = told(n, wrong.map(w => w.text), 'saved');
      if (n) page.sheet = null;
    } catch (problem) {
      if (!problem.reasons) throw problem;
      news = message('Nobody can tell yet whether these ratings are saved. Press Save again', problem.reasons.map(r => r.text));
    }
    fill(outcome, news);
    showCount();
    (first ?? news)?.focus();
    if (emptied.length) askAbout(emptied);
  }

  function askAbout([{ list, emptied }, ...later]) {
    const why = askWhy({
      path: list.path, one: 'rating', load: async () => list.of(await read()), nameOf, valueOf: list.valueOf,
      cells: emptied.map(r => ({ name: r.l.enrolmentId, text: `${r.l.displayName}: ${parted(r[list.keep])[0]}`, was: r[list.keep] })),
      cancel: () => { for (const r of emptied) { list.back(r); show(r); } fill(outcome); showCount(); },
      after(taken, problems) {
        for (const id of taken) { const r = rowOf(id); r[list.keep] = ''; list.empty(r); show(r); }
        learn(list, problems);
        page.sheet = null;
        const news = told(taken.length, [...problems].map(([id, p]) => `${rowOf(id).l.displayName}: ${p.text}`), 'taken back');
        fill(outcome, news);
        news.focus();
        showCount();
        if (later.length) askAbout(later);
      },
    });
    outcome.append(why);
    why.querySelector('textarea').focus();
  }

  showCount();
  return h('div', { id: 'ratings' },
    page.isLocked() && page.mayWrite && h('p.note.space-below', { id: 'locked' }, `${capital(theTerm(term))} is locked for this class, so its ratings cannot change. The principal can open it again.`),
    h('p.space-below', null, 'This grade level has ratings and no numbers.', mayWrite && ' Choose "None yet" to take back a rating that was saved.'),
    page.learners.length ? h('ul.roll', null, rows.map(line)) : h('p.hint', null, 'Nobody is enrolled in this section yet.'),
    outcome, mayWrite && h('div.actions.bar-below', null, go));
}
