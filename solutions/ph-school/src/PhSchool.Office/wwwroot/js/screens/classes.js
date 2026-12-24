import { get } from '../api.js';
import { saveCells } from '../cells.js';
import { button, done, fill, h, linkButton, mainButton, message, table, top } from '../dom.js';
import { editor, panel } from '../editor.js';
import { all, kept } from '../records.js';
import { byName, count, ownNames, readNumber, sectionName, shortDate, statusWords, today, yearName } from '../words.js';
import { changed, mayLeave, settled } from '../work.js';
import { gradesPlace } from './grades.js';

const UNSAVED = 'scores';
// The kinds of assessment the server knows.
const COUNTS_FOR = [['written-work', 'Written work'], ['performance-task', 'Performance task'], ['summative-test-1', 'First summative test'], ['summative-test-2', 'Second summative test'], ['term-examination', 'Term examination']];
const countsFor = code => COUNTS_FOR.find(c => c[0] === code)?.[1] ?? code;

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
    top(mine ? 'My classes' : 'Classes', mine ? `The classes you teach in ${yearName(office.year.StartYear)}.` : 'Open a class to see its learners and scores. Only its own teacher can type scores.'),
    table({ id: 'classes', empty: mine ? 'No class has your name yet. Ask the registrar to set you as its teacher.' : 'No class yet. Add one under School set-up.' }, [
      { label: 'Class', cell: c => linkButton(c.subject, () => office.go('classes', { cls: c.id }), { 'data-class': c.id }) },
      { label: 'Section', cell: c => sectionName(c.section) },
      ...(mine ? [] : [{ label: 'Teacher', cell: c => c.TeacherName ?? 'Name not typed yet' }]),
    ], rows),
  ];
}

const currentTerm = terms => { const day = today(); return terms.find(t => t.StartsOn <= day && day <= t.EndsOn) ?? terms[0]; };

async function learnersOf(cls) {
  const found = [];
  for (let page = 1; ; page++) {
    const answer = await get(`/api/schools/classes/${cls}/learners?pageSize=100&page=${page}`);
    found.push(...answer.items);
    if (found.length >= answer.totalItems || !answer.items.length) break;
  }
  const names = ownNames(found.map(l => ({ id: l.learnerId, name: l.displayName })), l => l.name);
  return found.map(l => ({ ...l, displayName: names.get(l.learnerId) }));
}

async function onePage(office, { cls, term }) {
  const [classes, terms] = await Promise.all([classesOf(office), kept('school-term', { SchoolYear: office.year.id })]);
  const back = h('p', null, linkButton('Back to all classes', () => office.go('classes'), { id: 'back' }));
  const it = classes.find(c => c.id === cls);
  if (!it) return [back, message('This class is not one of yours in this school year', [])];
  terms.sort((a, b) => a.Number - b.Number);
  const page = {
    office, cls: it, terms, term: terms.find(t => t.id === term) ?? currentTerm(terms), box: h('div'),
    learners: await learnersOf(cls),
    mayWrite: office.me.creates('score') && it.Teacher === office.me.userId,
  };
  if (page.term) await drawScores(page);
  return [
    back, top(it.subject, `${sectionName(it.section)}, ${count(page.learners.length, 'learner')}`, button('Print', () => window.print())),
    page.term ? page.box : h('p.note', null, 'This school year has no terms yet. The registrar adds them under School set-up.'),
    gradesPlace(),
    h('section.gap', { id: 'class-list' }, table({ caption: 'Class list', empty: 'Nobody is enrolled in this section yet.' }, [
      { label: 'Name', cell: l => l.displayName }, { label: 'Sex', cell: l => l.sex }, { label: 'Status', cell: l => statusWords(l.status) },
    ], page.learners)),
  ];
}

async function drawScores(page, news) {
  const { cls, term, box, learners, office } = page;
  const [items, scores] = await Promise.all([all('class-record-item', { Class: cls.id, Term: term.id }), all('score', { Class: cls.id })]);
  items.sort((a, b) => a.GivenOn < b.GivenOn ? -1 : a.GivenOn > b.GivenOn ? 1 : byName(a.Title, b.Title));
  const working = h('div');
  const edit = item => async () => {
    if (!mayLeave()) return;
    settled(UNSAVED);
    fill(working, panel(item ? 'Change the item' : 'Add an item to the class record', await editor({
      type: 'class-record-item', id: item?.id, fixed: { Class: cls.id }, lockedAfter: ['Term'], year: office.year.id, values: { Term: term.id, GivenOn: today() },
      cancel: () => drawScores(page),
      choices: { Component: COUNTS_FOR },
      labels: { Component: 'Counts for', HighestPossibleScore: 'Highest possible score', GivenOn: 'Given on' },
      after: async (id, typed) => { page.term = page.terms.find(t => t.id === typed.Term) ?? term; await drawScores(page, item ? 'The item is changed.' : 'The item is added. Type the scores below.'); },
    })));
    working.querySelector('input,select').focus();
  };
  fill(box,
    h('div.sub', { role: 'group', 'aria-label': 'Term' }, page.terms.map(t => button(t.Name, () => {
      if (!mayLeave()) return;
      settled(UNSAVED);
      page.term = t;
      drawScores(page);
    }, { 'aria-current': t.id === term.id ? 'true' : null, 'data-term': t.Number }))),
    news && h('div.space-below', null, done(news)),
    page.mayWrite && h('p.actions.space-below', null, button('Add an item', edit(null), { id: 'add-item' })),
    working,
    items.length ? grid(page, items, scores, edit)
      : h('p.hint', { id: 'no-items' }, page.mayWrite ? `No quiz, exam or other item in the ${term.Name.toLowerCase()} yet. Add one, then type the scores.` : `No scores in the ${term.Name.toLowerCase()} yet.`));
  box.querySelector('.done')?.focus();
}

const cellName = (item, enrolment) => `${item}/${enrolment}`;

function grid(page, items, scores, edit) {
  const were = new Map(scores.map(s => [cellName(s.Item, s.Enrolment), String(s.Points)]));
  const outcome = h('div', { id: 'outcome' });
  const boxes = new Map();
  const asNumber = text => text.trim() === '' ? '' : String(readNumber(text) ?? text.trim());
  const note = (box, text) => { box.title = text ?? ''; if (text) box.setAttribute('aria-invalid', 'true'); else box.removeAttribute('aria-invalid'); };
  const differs = ([name, { box }]) => asNumber(box.value) !== (were.get(name) ?? '');
  const go = mainButton('', save, { id: 'save-scores' });
  const showCount = () => {
    const n = [...boxes].filter(differs).length;
    go.textContent = n ? `Save ${count(n, 'score')}` : 'Every score is saved';
    go.disabled = n === 0;
    if (n) changed(UNSAVED); else settled(UNSAVED);
  };

  const cell = (item, learner, r, c) => {
    const name = cellName(item.id, learner.enrolmentId);
    if (!page.mayWrite) return h('td', null, were.get(name) ?? '');
    const box = h('input', {
      inputmode: 'decimal', autocomplete: 'off', value: were.get(name) ?? '', 'aria-label': `${learner.displayName}, ${item.Title}, out of ${item.HighestPossibleScore}`, 'data-r': r, 'data-c': c,
      oninput: () => { note(box, null); box.toggleAttribute('data-changed', differs([name, { box }])); showCount(); },
    });
    boxes.set(name, { box, item, learner });
    return h('td', null, box);
  };

  const wrongWith = (item, text) => text === '' ? 'A saved score cannot be emptied yet. Type the right score.'
    : readNumber(text) === null ? 'Type a number such as 15 or 15.5.'
      : readNumber(text) > item.HighestPossibleScore ? `The highest possible score is ${item.HighestPossibleScore}.` : null;

  async function save() {
    const changes = new Map();
    const problems = [];
    for (const [name, one] of [...boxes].filter(differs)) {
      const wrong = wrongWith(one.item, one.box.value.trim());
      note(one.box, wrong);
      if (wrong) problems.push([one, wrong]);
      else changes.set(name, { was: were.get(name) ?? '', now: asNumber(one.box.value), data: { Item: one.item.id, Class: page.cls.id, Enrolment: one.learner.enrolmentId, Points: Number(asNumber(one.box.value)) } });
    }
    go.disabled = true;
    try {
      if (changes.size) {
        const answer = await saveCells({ type: 'score', load: () => all('score', { Class: page.cls.id }), nameOf: s => cellName(s.Item, s.Enrolment), valueOf: s => String(s.Points), changes });
        for (const [name, value] of answer.saved) { were.set(name, value); boxes.get(name).box.removeAttribute('data-changed'); }
        for (const [name, { text, was }] of answer.problems) { if (was !== undefined) were.set(name, was); note(boxes.get(name).box, text); problems.push([boxes.get(name), text]); }
        tell(answer.saved.size, problems);
      } else tell(0, problems);
    } catch (problem) {
      if (!problem.reasons) throw problem;
      const box = message('No score was saved', problem.reasons.map(r => r.text));
      fill(outcome, box);
      box.focus();
    }
    showCount();
  }

  function tell(n, problems) {
    const box = problems.length
      ? message(`${n ? `${count(n, 'score')} saved. ` : ''}${count(problems.length, 'score')} not saved`, problems.map(([{ learner, item }, text]) => `${learner.displayName}, ${item.Title}: ${text}`))
      : done(`${count(n, 'score')} saved.`);
    fill(outcome, box);
    if (problems.length) problems[0][0].box.focus(); else box.focus();
  }

  showCount();
  return [
    h('div.scroll', { onkeydown: moveInGrid }, h('table.sheet', { id: 'scores' },
      h('thead', null, h('tr', null, h('th.name', { scope: 'col' }, 'Learner'), items.map(i => h('th.item', { scope: 'col' }, i.Title, h('small', null, countsFor(i.Component)), h('small', null, shortDate(i.GivenOn)),
        page.mayWrite && linkButton('Change', edit(i), { 'aria-label': `Change ${i.Title}` }))))),
      h('tbody', null, h('tr.top-score', null, h('th.name', { scope: 'row' }, 'Highest possible score'), items.map(i => h('td', null, String(i.HighestPossibleScore)))),
        page.learners.map((l, r) => h('tr', null, h('th.name', { scope: 'row' }, l.displayName, l.status !== 'Enrolled' && h('small', null, statusWords(l.status))), items.map((i, c) => cell(i, l, r, c))))))),
    page.mayWrite && [h('p.hint.space-above', null, 'Enter and the arrow keys go up and down. Leave a box empty when there is no score yet.'), outcome, h('div.actions.bar-below', null, go)],
  ];
}

// Teachers type one column at a time, straight down their own list.
function moveInGrid(e) {
  const step = { Enter: e.shiftKey ? -1 : 1, ArrowDown: 1, ArrowUp: -1 }[e.key];
  if (!step || !e.target.dataset.r) return;
  e.preventDefault();
  const next = e.currentTarget.querySelector(`[data-c="${e.target.dataset.c}"][data-r="${Number(e.target.dataset.r) + step}"]`);
  next?.focus();
  next?.select();
}

export const classes = {
  id: 'classes', label: 'Classes', shows: me => me.reads('class') && me.reads('score') && me.can('read_class_list'),
  draw: (office, more) => !office.year ? [top('Classes', 'There is no school year yet.')] : more.cls ? onePage(office, more) : list(office),
};
