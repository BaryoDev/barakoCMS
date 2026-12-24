import { Refused, call, get, post } from '../api.js';
import { button, done, facts, fill, h, linkButton, message, table, top } from '../dom.js';
import { editor, panel } from '../editor.js';
import { PRIVATE_FILE, saveFile } from '../files.js';
import { form } from '../form.js';
import { recordList } from '../list.js';
import { all, change, kept, open, sectionList, staffMember } from '../records.js';
import { count, dayOf, plainWords, shortDate, theTerm, today, yearName } from '../words.js';

const DECISION = 'head-decision';
const REASON_ONLY = ['DecidedOn', 'Reason', 'Document'];
// What the school head can decide about one learner in one year, and the boxes each needs.
const ABOUT = {
  absences: { title: 'Many absences', ask: 'Record what you decided about the absences', only: ['Exempted', ...REASON_ONLY], must: ['Exempted'], said: d => d.Exempted ? 'Credit is still given' : 'No credit is given' },
  promotion: { title: 'Promotion', ask: 'Record what you decided about the promotion', only: ['Outcome', 'DecidedOn', 'Reason', 'Document'], must: ['Outcome'], said: d => plainWords(d.Outcome) },
  retention: { title: 'Staying in the grade level', ask: 'Record whether the learner stays in the grade level', only: ['Retain', 'DecidedOn', 'ParentsConsultedOn', 'Interventions', 'Reason', 'Document'], must: ['Retain'], said: d => d.Retain ? 'Stays in the grade level' : 'Goes on' },
};
const WORDS = {
  labels: { Exempted: 'Credit is still given', Retain: 'The learner stays in the grade level', Outcome: 'What you decided', DecidedOn: 'Decided on', ParentsConsultedOn: 'Parents were consulted on', Interventions: 'What was done to help before this', Document: 'Paper it is written in' },
  hints: { Document: 'Such as the letter of the parents or a medical certificate, and where it is kept.' },
};

// One learner: what a card given out now would print, what still holds it back, and the cards given out before.
export async function cardPage(office, { section, enrolment, term }) {
  const { me } = office;
  const [members, found] = await Promise.all([me.can('read_class_list') ? sectionList(section) : get(`/api/schools/sections/${section}/grades`).then(a => a.learners), kept('school-term', { SchoolYear: office.year.id })]);
  const back = h('p', null, linkButton('Back to the section', () => office.go('cards', { section, term }), { id: 'back' }));
  const it = members.find(l => l.enrolmentId === enrolment);
  if (!it) return [back, message('This learner is not in this section any more', [])];
  const terms = [...found].sort((a, b) => a.Number - b.Number);
  const box = h('div');
  const page = { office, me, it, enrolment, terms, through: terms.find(t => t.Number === term) ?? terms[0], box };
  page.draw = async (news, opened) => {
    box.classList.add('busy');
    fill(box, await inside(page, news, opened));
    box.classList.remove('busy');
    (opened ? box.querySelector('.panel input,.panel select,.panel textarea') : box.querySelector('.done'))?.focus();
  };
  if (page.through) await page.draw();
  return [
    back, top(it.displayName, `Report card, ${yearName(office.year.StartYear)}`, me.reads('learner') && it.learnerId && button('Open the learner', () => office.go('learners', { learner: it.learnerId }))),
    h('p.note.paper-only', null, 'For the office only. This is not the report card. The card is printed from its own file.'),
    page.through ? box : h('p.note', null, 'This school year has no terms yet. The registrar adds them under School set-up.'),
  ];
}

async function inside(page, news, opened) {
  if (page.me.reads('remedial-mark')) page.subjects = await kept('subject');
  const { me, enrolment, terms, through } = page;
  const atEnd = through === terms.at(-1);
  const [draft, issued, decisions] = await Promise.all([
    draftOf(enrolment, through.Number), me.can('read_issued_report_cards') ? get(`/api/schools/enrolments/${enrolment}/report-cards`) : null,
    atEnd && me.reads(DECISION) ? decisionsOf(page, opened) : null,
  ]);
  const remedial = atEnd && me.reads('remedial-mark') ? await remedialMarks(page, draft.card) : null;
  const work = h('div', { id: 'card-work' });
  return h('div.stacked', null,
    h('div', null, h('div.sub', { role: 'group', 'aria-label': 'Report card through' }, terms.map(t => button(`Through ${theTerm(t)}`, () => { page.through = t; page.draw(); }, { 'aria-current': t === through ? 'true' : null, 'data-term': t.Number }))),
      news && h('div.space-below', null, done(...[news].flat())),
      draft.card ? printed(draft.card) : message('No card can be given out yet', draft.reasons),
      draft.forStaff.length > 0 && h('div.note.space-above', { id: 'for-staff' }, h('p', null, h('b', null, draft.card ? 'Look at this before it goes out. It is not printed on the card' : 'Also look at this')), h('ul.plain', null, draft.forStaff.map(t => h('li', null, t)))),
      draft.card && me.can('issue_report_cards') && [h('p.actions.space-above', null, h('button.main', { type: 'button', id: 'issue', onclick: () => { fill(work, issueForm(page, draft, issued, () => fill(work))); work.querySelector('textarea').focus(); } }, 'Give out this card')), work]),
    decisions, remedial, issued && await givenOut(page, issued.issued));
}

async function draftOf(enrolment, through) {
  try {
    return await get(`/api/schools/enrolments/${enrolment}/report-card?throughTerm=${through}`);
  } catch (problem) {
    if (!(problem instanceof Refused) || problem.status !== 409) throw problem;
    return { card: null, reasons: problem.reasons.map(r => r.text), forStaff: [] };
  }
}

const shownDays = n => n == null ? '' : String(n);

function printed(card) {
  const terms = card.rows[0]?.terms.length ?? 0;
  return h('div.card-shown', { id: 'card' },
    h('p', null, h('b', null, [card.title, card.edition].filter(Boolean).join(', '))), card.replaces && h('p.hint', null, card.replaces), h('p.hint.space-below', null, `${card.displayName}, ${card.section}, ${card.schoolYear}, through term ${card.throughTerm}`),
    h('div.scroll', null, h('table.sheet', { id: 'card-rows' },
      h('thead', null, h('tr', null, h('th.name', { scope: 'col' }, 'Learning area'), Array.from({ length: terms }, (_, i) => h('th', { scope: 'col' }, `Term ${i + 1}`)), h('th', { scope: 'col' }, 'Final'))),
      h('tbody', null, card.rows.map(r => h('tr', null, h('th', { scope: 'row', class: /^\s/.test(r.area) ? 'name part' : 'name' }, r.area.trim(), r.descriptor && h('small', null, r.descriptor)), r.terms.map(t => h('td', null, t)), h('td', null, h('b', null, r.final), r.remark && h('small', null, r.remark))))))),
    h('div.space-above', null, facts([card.generalAverage && ['General average', card.generalAverage], card.remark && ['Remark', card.remark], card.comment && ['Comment', card.comment]])),
    card.attendance.length > 0 && (card.attendance.every(a => a.present == null) ? h('p.space-above', null, 'The attendance on it is blank.') : table({ id: 'card-days', caption: 'Attendance' }, [
      { label: 'Term', cell: a => `Term ${a.term}` }, { label: 'Class days', num: true, cell: a => shownDays(a.classDays) }, { label: 'Present', num: true, cell: a => shownDays(a.present) },
      { label: 'Absent', num: true, cell: a => shownDays(a.absent) }, { label: 'Late', num: true, cell: a => shownDays(a.late) },
    ], card.attendance)),
    card.notes.length > 0 && h('div.space-above', null, h('p', null, h('b', null, 'Notes printed on the card')), h('ul.plain', null, card.notes.map(n => h('li', null, n)))));
}

// Every place on the card that would be printed empty, in words.
function blanksOf(card, isLast) {
  const terms = Array.from({ length: card.throughTerm }, (_, i) => i);
  const rows = card.rows.flatMap(r => [...terms.filter(i => !r.terms[i]).map(i => `Term ${i + 1}`), isLast && !r.final && 'Final grade'].filter(Boolean).map(what => `${r.area.trim()}: ${what}`));
  return [...rows, isLast && !card.generalAverage && 'General average', isLast && !card.remark && 'Remark', ...card.attendance.filter(a => a.present == null).map(a => `Attendance of term ${a.term}`)].filter(Boolean);
}

function issueForm(page, draft, issued, cancel) {
  const { it, enrolment, through } = page;
  const blanks = blanksOf(draft.card, through === page.terms.at(-1));
  const version = (issued?.issued.filter(i => i.throughTerm === through.Number).length ?? 0) + 1;
  const node = panel(`Give out the card of ${it.displayName} through ${theTerm(through)}?`, form({
    fields: [{ name: 'comment', label: 'Comment printed on the card', type: 'long', max: 500 }],
    action: blanks.length ? 'Yes, give it out with empty places' : 'Yes, give it out', cancel,
    async save({ comment }, key) {
      const answer = await post(`/api/schools/enrolments/${enrolment}/report-cards`, { throughTerm: through.Number, comment }, key);
      const unpaid = answer.release && answer.release.mayWithhold !== 'No' ? answer.release.reason : null;
      return () => page.draw([`The card is given out as version ${answer.version}. Save its file below, and print it from there.`, unpaid]);
    },
  }), `The card is kept exactly as it is above, as version ${version}. It never changes. When something was wrong, correct the records and give out a new version.${draft.forStaff.length ? ' Some things to look at are still listed above.' : ''}`);
  if (blanks.length) node.querySelector('form').before(h('div.note.space-below', { id: 'blanks' }, h('p', null, h('b', null, `${count(blanks.length, 'place')} on it ${blanks.length === 1 ? 'is' : 'are'} empty`)), h('ul.plain', null, blanks.map(b => h('li', null, b)))));
  return node;
}

async function givenOut({ me, box }, cards) {
  const people = me.can('read_staff_list') ? new Map(await Promise.all([...new Set(cards.map(c => c.by))].map(async id => [id, (await staffMember(id))?.displayName]))) : new Map();
  const told = h('div');
  const save = async c => {
    try {
      await saveFile(await call('GET', c.file), `report-card-term-${c.throughTerm}-version-${c.version}.xlsx`);
      fill(told, done(`The file is in your downloads. Open it to print it. ${PRIVATE_FILE}`));
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      fill(told, message('The file was not made', problem.reasons.map(r => r.text)));
    }
    told.firstChild.focus();
  };
  const same = c => c.differences == null ? h('p', null, `It cannot be compared with the records of today. ${c.whyNotCompared.join(' ')}`)
    : c.differences.length === 0 ? h('p', null, 'The records still say the same.')
      : [h('p', null, h('b', null, `${count(c.differences.length, 'thing')} in the records ${c.differences.length === 1 ? 'is' : 'are'} not the same any more`)),
        table({ 'data-differences': c.id }, [{ label: 'What', cell: d => d.where }, { label: 'On this card', cell: d => d.was || 'Empty' }, { label: 'In the records now', cell: d => d.now || 'Empty' }], c.differences)];
  return h('section', { id: 'given-out' }, h('h3', null, 'Cards given out'), told,
    cards.length === 0 ? h('p.hint', null, 'None yet in this school year.') : cards.map(c => h('div.note.space-above', { 'data-issue': c.id },
      h('p', null, h('b', null, `Through term ${c.throughTerm}, version ${c.version}`), `, given out on ${shortDate(dayOf(c.at))}${people.get(c.by) ? ` by ${people.get(c.by)}` : ''}${c.card.replaces ? `. ${c.card.replaces}` : ''}`),
      same(c), h('p.actions.space-above', null, button('Save the Excel file', () => save(c), { 'data-file': c.id })),
      h('details.space-above', null, h('summary', null, 'See this card'), printed(c.card)))));
}

// The decisions of the school head, one of each kind at most. One that was cancelled is used again.
async function decisionsOf(page, opened) {
  const { me, enrolment, office } = page;
  const rows = await all(DECISION, { Enrolment: enrolment });
  const standing = rows.filter(d => !d.Cancelled);
  const mayWrite = me.creates(DECISION) && me.changes(DECISION);
  const reopen = about => page.draw(null, { about });
  const node = opened?.about && await editor({
    type: DECISION, id: rows.find(d => d.About === opened.about)?.id, fixed: { Enrolment: enrolment, About: opened.about, Cancelled: false }, blame: ABOUT[opened.about].must[0], only: ABOUT[opened.about].only, must: ABOUT[opened.about].must, values: { DecidedOn: today() },
    office, ...WORDS, action: 'Save the decision', cancel: () => page.draw(), after: () => page.draw('The decision is saved. Look at the card again.'),
  });
  const cancelling = d => panel(`Cancel the decision about ${ABOUT[d.About].title.toLowerCase()}?`, form({
    fields: [], action: 'Yes, cancel the decision', cancel: () => page.draw(),
    async save(values, key) {
      const now = await open(d.id);
      await change(DECISION, d.id, { ...now.data, Cancelled: true }, now.tag, key);
      return () => page.draw('The decision is cancelled. It stays on record.');
    },
  }));
  const box = h('div');
  return h('section', { id: 'decisions' }, h('h3', null, 'Decisions of the school head'),
    h('p.hint.space-below', null, 'For what the rules leave to the school head. Without one the card says what is still open.'),
    node && panel(ABOUT[opened.about].ask, node), box,
    table({ id: 'decided', empty: 'None recorded.' }, [
      { label: 'About', cell: d => ABOUT[d.About]?.title ?? plainWords(d.About) }, { label: 'Decided', cell: d => [ABOUT[d.About]?.said(d), d.Reason && h('small', null, d.Reason)] }, { label: 'On', cell: d => shortDate(d.DecidedOn) },
      ...(mayWrite ? [{ label: '', cell: d => h('span.pair', null, linkButton('Change', () => reopen(d.About), { 'aria-label': `Change the decision about ${ABOUT[d.About].title}` }), linkButton('Cancel it', () => { fill(box, cancelling(d)); box.querySelector('button').focus(); }, { 'aria-label': `Cancel the decision about ${ABOUT[d.About].title}` })) }] : []),
    ], standing),
    mayWrite && !node && h('p.actions.space-above', null, Object.entries(ABOUT).filter(([about]) => !standing.some(d => d.About === about)).map(([about, a]) => button(a.title, () => reopen(about), { 'data-decision': about }))));
}

// The whole learning areas on the card. A part of one has no mark of its own.
const areasOf = (page, card) => {
  const names = card?.rows.filter(r => !/^\s/.test(r.area)).map(r => r.area.toLowerCase());
  return page.subjects.filter(s => !names || names.includes(s.Name.toLowerCase())).map(s => [s.id, s.Name]);
};

const remedialMarks = (page, card) => recordList(page.office, {
  type: 'remedial-mark', title: 'Summer Remedial Class', one: 'a remedial mark', where: { Enrolment: page.enrolment }, redrawAll: text => page.draw(text), empty: 'No mark. Add one when a learner finished the class in a subject that was not passed.',
  note: 'For a whole learning area that was not passed.',
  editing: { blame: 'Subject', choices: { Subject: areasOf(page, card) }, fixed: { Enrolment: page.enrolment }, onlyLater: ['Cancelled'], labels: { Subject: 'Learning area', CompletedOn: 'Finished on', Cancelled: 'Cancelled, it was a mistake' } },
  columns: [{ label: 'Learning area', cell: m => page.subjects?.find(s => s.id === m.Subject)?.Name ?? 'A subject' }, { label: 'Mark', num: true, cell: m => m.Cancelled ? `${m.Mark}, cancelled` : String(m.Mark) }, { label: 'Finished on', cell: m => shortDate(m.CompletedOn) }],
});
