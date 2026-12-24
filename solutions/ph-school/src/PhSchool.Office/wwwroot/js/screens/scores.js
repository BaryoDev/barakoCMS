import { Refused, put } from '../api.js';
import { askWhy, standing } from '../clearing.js';
import { button, done, fill, h, linkButton, mainButton, message } from '../dom.js';
import { editor, panel } from '../editor.js';
import { once } from '../once.js';
import { classRecords } from '../records.js';
import { excusedCells, excusesOf } from './excuses.js';
import { byName, capital, count, readNumber, shortDate, statusWords, theTerm, today } from '../words.js';
import { changed, mayLeave, settled } from '../work.js';

const UNSAVED = 'scores';
const MOST_AT_ONCE = 500;
// The kinds of assessment the server knows.
const COUNTS_FOR = [['written-work', 'Written work'], ['performance-task', 'Performance task'], ['summative-test-1', 'First summative test'], ['summative-test-2', 'Second summative test'], ['term-examination', 'Term examination']];
const countsFor = code => COUNTS_FOR.find(c => c[0] === code)?.[1] ?? code;
const cellName = (item, enrolment) => `${item}/${enrolment}`;
const nameOf = score => cellName(score.itemId, score.enrolmentId);
const valueOf = score => String(score.points);

// The scores of a term are read once while the page of the class is open. What is saved here is put in, and a
// save says what was there, so the server tells when somebody else changed a score meanwhile.
async function read(page, term) {
  if (!page.records.has(term.id)) {
    const { items, scores, excuses } = await classRecords(page.cls.id, term.id);
    items.sort((a, b) => a.givenOn < b.givenOn ? -1 : a.givenOn > b.givenOn ? 1 : byName(a.title, b.title));
    page.records.set(term.id, { items, excuses, scores: new Map(standing(scores).map(s => [nameOf(s), valueOf(s)])) });
  }
  return page.records.get(term.id);
}

export async function scoresPart(page) {
  const { cls, term, office } = page;
  const { items, scores, excuses } = await read(page, term);
  const mayWrite = page.mayWrite && !page.isLocked();
  const working = h('div');
  const edit = item => async () => {
    if (!mayLeave()) return;
    settled(UNSAVED);
    fill(working, panel(item ? 'Change the item' : 'Add an item to the class record', await editor({
      type: 'class-record-item', id: item?.id, fixed: { Class: cls.id }, lockedAfter: ['Term'], office, values: { Term: term.id, GivenOn: today() },
      cancel: () => page.draw(),
      choices: { Component: COUNTS_FOR },
      labels: { Component: 'Counts for', HighestPossibleScore: 'Highest possible score', GivenOn: 'Given on' },
      after: async (id, typed) => {
        page.sheet = null;
        page.records.clear();
        page.term = page.terms.find(t => t.id === typed.Term) ?? term;
        await page.draw(item ? 'The item is changed.' : 'The item is added. Type the scores below.');
      },
    })));
    working.querySelector('input,select').focus();
  };
  const when = theTerm(term);
  const came = page.cameWithGrade();
  const mayBeExcused = page.learners.filter(l => l.status === 'Enrolled' && !came.has(l.enrolmentId));
  return [
    page.isLocked() && page.mayWrite && h('p.note.space-below', { id: 'locked' }, `${capital(when)} is locked for this class, so its scores cannot change. The principal can open it again.`),
    mayWrite && h('p.actions.space-below', null, button('Add an item', edit(null), { id: 'add-item' })),
    working,
    items.length ? grid(page, term, { items, scores, excuses }, mayWrite && edit)
      : h('p.hint', { id: 'no-items' }, mayWrite ? `No quiz, exam or other item in ${when} yet. Add one, then type the scores.` : `No scores in ${when} yet.`),
    await excusesOf(page, { items, excuses }, mayBeExcused, working),
  ];
}

const asNumber = text => text.trim() === '' ? '' : String(readNumber(text) ?? text.trim());
const wrongWith = (item, text) => text === '' ? null
  : readNumber(text) === null ? 'Type a number such as 15 or 15.5.'
    : readNumber(text) > item.highestPossibleScore ? `The highest possible score is ${item.highestPossibleScore}.` : null;
const note = (box, text) => { box.title = text ?? ''; if (text) box.setAttribute('aria-invalid', 'true'); else box.removeAttribute('aria-invalid'); };

function grid(page, term, { items, scores, excuses }, edit) {
  let were = scores;
  const outcome = h('div', { id: 'outcome' });
  const boxes = new Map();
  const differs = ([name, { box }]) => asNumber(box.value) !== (were.get(name) ?? '');
  const go = mainButton('', save, { id: 'save-scores' });
  const send = once((rows, key) => put(`/api/schools/classes/${page.cls.id}/scores`, { scores: rows.map(({ itemId, enrolmentId, points, was }) => ({ itemId, enrolmentId, points, was })) }, key));

  const cameWithGrade = page.cameWithGrade();
  // The section a learner left can still correct what was given before that day.
  const wasHere = (learner, item) => learner.status !== 'Moved' || item.givenOn < learner.leftOn;
  const excused = excusedCells(excuses, cellName);

  const showCount = () => {
    for (const one of boxes) one[1].box.toggleAttribute('data-changed', differs(one));
    const n = [...boxes].filter(differs).length;
    go.textContent = n ? `Save ${count(n, 'score')}` : 'Every score is saved';
    go.disabled = n === 0;
    if (n) changed(UNSAVED); else settled(UNSAVED);
  };

  const cell = (item, learner, c) => {
    const name = cellName(item.id, learner.enrolmentId);
    if (excused.has(name)) return h('td.excused', null, 'Excused');
    if (!edit || !wasHere(learner, item) || cameWithGrade.has(learner.enrolmentId)) return h('td', null, were.get(name) ?? '');
    const box = h('input', {
      inputmode: 'decimal', autocomplete: 'off', value: were.get(name) ?? '', 'aria-label': `${learner.displayName}, ${item.title}, out of ${item.highestPossibleScore}`, 'data-c': c,
      oninput: () => { note(box, null); showCount(); },
    });
    boxes.set(name, { name, box, item, learner });
    return h('td', null, box);
  };

  async function save() {
    const problems = [];
    const rows = [];
    const emptied = [];
    for (const [name, one] of [...boxes].filter(differs)) {
      const text = one.box.value.trim();
      const wrong = wrongWith(one.item, text);
      note(one.box, wrong);
      if (wrong) problems.push([one, wrong]);
      else if (text === '') emptied.push(one);
      else rows.push({ name, itemId: one.item.id, enrolmentId: one.learner.enrolmentId, points: Number(asNumber(text)), was: were.has(name) ? Number(were.get(name)) : null });
    }
    go.disabled = true;
    let saved = 0;
    try {
      for (let i = 0; i < rows.length; i += MOST_AT_ONCE) saved += await sendRows(rows.slice(i, i + MOST_AT_ONCE), problems);
      if (saved || problems.length) tell(saved, problems);
      if (emptied.length) askAbout(emptied, saved || problems.length);
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      const box = message(saved ? `${count(saved, 'score')} saved. The others are not` : 'These scores are not saved', problem.reasons.map(r => r.text));
      fill(outcome, box);
      box.focus();
    }
    if (saved) page.sheet = null;
    showCount();
  }

  // The server saves all of them or none. What it names is taken out and told, and the rest is sent again.
  async function sendRows(rows, problems) {
    let left = rows;
    while (left.length) {
      try {
        const { late } = await send(left);
        if (late) return readAgain();
        for (const { name, points } of left) were.set(name, String(points));
        return left.length;
      } catch (problem) {
        const named = problem instanceof Refused ? namedIn(problem, left) : [];
        if (!named.length) throw problem;
        for (const { row, text, now } of named) {
          if (now !== undefined) { if (now === null) were.delete(row.name); else were.set(row.name, String(now)); }
          note(boxes.get(row.name).box, text);
          problems.push([boxes.get(row.name), text]);
        }
        left = left.filter(row => !named.some(n => n.row === row));
      }
    }
    return 0;
  }

  // An answer was lost, and the scores of that press are the ones that were saved. The boxes keep what is typed now.
  async function readAgain() {
    page.sheet = null;
    page.records.delete(term.id);
    were = (await read(page, term)).scores;
    throw new Refused(409, [{ text: 'It worked the first time you pressed. What you changed after that is not saved yet. Press Save once more.' }]);
  }

  function namedIn({ answer, reasons }, rows) {
    const conflicts = (answer?.conflicts ?? []).map(c => ({
      row: rows.find(r => r.itemId === c.itemId && r.enrolmentId === c.enrolmentId), now: c.now,
      text: c.now === null ? 'Somebody else took this score back. Look, then save again to enter it.' : `Somebody else saved ${c.now} here. Look, then save again to replace it.`,
    }));
    const refused = (answer?.errors ?? []).map((e, i) => ({ row: rows[/^scores\[(\d+)\]/i.exec(e.name)?.[1]], text: reasons[i]?.text ?? e.reason }));
    return [...conflicts, ...refused].filter((one, i, both) => one.row && both.findIndex(x => x.row === one.row) === i);
  }

  function askAbout(emptied, told) {
    const cells = emptied.map(({ name, item, learner }) => ({
      name, text: `${learner.displayName}, ${item.title}: ${were.get(name)}`, was: were.get(name),
    }));
    const why = askWhy({
      path: 'scores', one: 'score', cells, load: async () => (await classRecords(page.cls.id, term.id)).scores, nameOf, valueOf,
      cancel: () => { for (const { name, box } of emptied) box.value = were.get(name) ?? ''; fill(outcome); showCount(); },
      after(taken, problems) {
        for (const name of taken) were.delete(name);
        for (const [name, { was }] of problems) if (was !== undefined) were.set(name, was);
        page.sheet = null;
        tell(taken.length, [...problems].map(([name, { text }]) => [boxes.get(name), text]), 'taken back');
        showCount();
      },
    });
    if (told) outcome.append(why); else fill(outcome, why);
    why.querySelector('textarea').focus();
  }

  function tell(n, problems, did = 'saved') {
    const texts = new Set(problems.map(p => p[1]));
    const lines = problems.length > 3 && texts.size === 1 ? [[...texts][0]] : problems.map(([{ learner, item }, text]) => `${learner.displayName}, ${item.title}: ${text}`);
    const box = problems.length ? message(`${n ? `${count(n, 'score')} ${did}. ` : ''}${count(problems.length, 'score')} not ${did}`, lines) : done(`${count(n, 'score')} ${did}.`);
    fill(outcome, box);
    if (problems.length) problems[0][0].box.focus(); else box.focus();
  }

  showCount();
  return [
    h('div.scroll', { onkeydown: moveInGrid }, h('table.sheet', { id: 'scores' },
      h('thead', null, h('tr', null, h('th.name', { scope: 'col' }, 'Learner'), items.map(i => h('th.item', { scope: 'col' }, i.title, h('small', null, countsFor(i.component)), h('small', null, shortDate(i.givenOn)),
        edit && linkButton('Change', edit(i), { 'aria-label': `Change ${i.title}` }))))),
      h('tbody', null, h('tr.top-score', null, h('th.name', { scope: 'row' }, 'Highest possible score'), items.map(i => h('td', null, String(i.highestPossibleScore)))),
        page.learners.map(l => h('tr', null, h('th.name', { scope: 'row' }, l.displayName, l.status !== 'Enrolled' && h('small', null, statusWords(l.status)), cameWithGrade.has(l.enrolmentId) && h('small', null, 'Came with a grade')), items.map((i, c) => cell(i, l, c))))))),
    edit && [h('p.hint.space-above.on-screen', null, 'Enter and the arrow keys go up and down. Leave a box empty when there is no score yet. Empty a saved score to take it back.'), outcome, h('div.actions.bar-below', null, go)],
  ];
}

// Teachers type one column at a time, straight down their own list.
function moveInGrid(e) {
  const step = { Enter: e.shiftKey ? -1 : 1, ArrowDown: 1, ArrowUp: -1 }[e.key];
  if (!step || !e.target.dataset.c) return;
  e.preventDefault();
  const column = [...e.currentTarget.querySelectorAll(`[data-c="${e.target.dataset.c}"]`)];
  const next = column[column.indexOf(e.target) + step];
  next?.focus();
  next?.select();
}
