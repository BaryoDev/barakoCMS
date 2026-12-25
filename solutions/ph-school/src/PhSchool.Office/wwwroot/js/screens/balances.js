import { Refused, get } from '../api.js';
import { button, figure, fill, h, linkButton, message, select, table, top } from '../dom.js';
import { kept } from '../records.js';
import { count, grade, ownNames, peso, sectionName, shortDate, statusWords, today, yearName } from '../words.js';

const PART = 100;

const AGES = [['notDue', 'Not due yet'], ['days1To30', '1 to 30 days'], ['days31To60', '31 to 60 days'], ['days61To90', '61 to 90 days'], ['over90Days', 'Over 90 days']];

// What is in the balance without an age, or beside it, stands under it in words.
const beside = a => [
  a.dueDateNotDecided !== 0 && `${peso(a.dueDateNotDecided)} has no due date yet`,
  a.credit !== 0 && `${peso(a.credit)} paid ahead`,
  a.fromEarlierYears !== 0 && `${peso(a.fromEarlierYears)} from earlier years, not counted here`,
].filter(Boolean);

const money = amount => amount === 0 ? '' : peso(amount);
const COLUMNS = [
  ['Fees', a => peso(a.charged)], ['Discounts and vouchers', a => money(a.less)], ['Paid', a => money(a.paid)],
  ['Still to pay', a => [h('b', null, peso(a.balance)), beside(a).map(text => h('small', null, text))]],
  ...AGES.map(([key, label]) => [label, a => money(a[key])]),
];

const otherGrades = l => l.alsoChargedForGrades?.length > 0 && h('small', null, `Also charged for ${l.alsoChargedForGrades.map(grade).join(' and ')}. Void what no longer applies, on the account.`);

// One chosen section stands above the list already.
const placeOf = (l, chosen) => [!chosen && (l.section ? `${grade(l.gradeLevel)} ${l.section}` : grade(l.gradeLevel)), l.status !== 'Enrolled' && statusWords(l.status)].filter(Boolean).join('. ');

async function draw(office, { section, asOf }) {
  if (!office.year) return [top('Balances', 'There is no school year yet.')];
  const sections = office.me.reads('section') ? [...await kept('section', { SchoolYear: office.year.id })].sort((a, b) => a.GradeLevel - b.GradeLevel || a.Name.localeCompare(b.Name)) : [];
  const day = asOf ?? today();
  const go = change => office.go('balances', { section, asOf, ...change });
  const list = listOf(office, section, day);
  const box = h('div', { id: 'balances' });
  await list.next();
  const show = () => fill(box, shown(office, list, async () => { await list.next(); show(); }));
  show();

  // Paper gets the whole list, whatever part of it is on the screen.
  const print = async e => {
    e.target.disabled = true;
    box.classList.add('busy');
    try {
      while (!list.problem && list.items.length < list.answer.totalItems) await list.next();
      show();
    } finally {
      box.classList.remove('busy');
      e.target.disabled = false;
    }
    if (!list.problem) window.print();
  };

  return [
    top('What families owe', `${yearName(office.year.StartYear)}, up to ${shortDate(day)}. Who is the most past the due date comes first.`),
    h('div.top', null,
      sections.length > 0 && h('div.narrow', null, h('label', { for: 'balance-section' }, 'Section'), select([['', 'The whole school'], ...sections.map(s => [s.id, sectionName(s)])], section ?? '', { id: 'balance-section', onchange: e => go({ section: e.target.value || undefined }) })),
      h('div.actions', null, h('div', null, h('label', { for: 'as-of' }, 'Up to'), h('input', { id: 'as-of', type: 'date', value: day, onchange: e => { if (e.target.value) go({ asOf: e.target.value }); } })), button('Print the whole list', print, { id: 'print' }))),
    box,
  ];
}

/*
 * The list in parts. When somebody posts a payment between two parts, the totals change and a family can move
 * from one part to the other, so it is then read again from the start.
 */
function listOf(office, section, asOf) {
  const list = { section, items: [], answer: null, problem: null };
  const part = page => get(`/api/schools/balances?schoolYear=${office.year.StartYear}&asOf=${asOf}${section ? `&section=${encodeURIComponent(section)}` : ''}&page=${page}&pageSize=${PART}`);
  const same = answer => JSON.stringify([answer.totals, answer.totalItems]) === JSON.stringify([list.answer.totals, list.answer.totalItems]);
  list.next = async () => {
    try {
      const wanted = list.items.length + 1;
      while (list.items.length < wanted) {
        const answer = await part(list.items.length / PART + 1);
        const moved = list.answer && !same(answer);
        list.answer = answer;
        if (moved && list.items.length) { list.items = []; continue; }
        list.items.push(...answer.items);
        if (list.items.length >= answer.totalItems) break;
      }
    } catch (problem) {
      if (!(problem instanceof Refused) || ![404, 409].includes(problem.status)) throw problem;
      list.problem = problem;
    }
  };
  return list;
}

function shown(office, list, more) {
  if (list.problem) return message('The list cannot be worked out', list.problem.reasons.map(r => r.text), h('p', null, 'There is no total either, since it would leave somebody out. Open that account under Payments first.'));
  const { totals, totalItems } = list.answer;
  if (!totalItems) return h('p.note', { id: 'no-balances' }, 'Nothing is on an account here up to this day. When the entries are dated later, choose a later day above.');
  const left = totalItems - list.items.length;
  const names = ownNames(list.items.map(l => ({ id: l.learnerId, name: l.displayName })), l => l.name);
  const nameOf = l => names.get(l.learnerId);
  const node = table({ id: 'balance-list', caption: 'By learner' }, [
    { label: 'Learner', cell: l => [office.me.can('read_statement_of_account') ? linkButton(nameOf(l), () => office.go('payments', { learner: l.learnerId }), { 'data-account': l.learnerId }) : nameOf(l), placeOf(l, list.section) && h('small', null, placeOf(l, list.section)), otherGrades(l)] },
    ...COLUMNS.map(([label, cell]) => ({ label, num: true, cell: l => cell(l.amounts) })),
  ], list.items);
  node.append(h('tfoot', null, h('tr', { id: 'balance-totals' }, h('th', { scope: 'row' }, `All ${count(totalItems, 'learner')}`), COLUMNS.map(([label, cell]) => h('td.num', { 'data-l': label }, cell(totals))))));
  node.classList.add('tight');
  return [
    h('dl.figures', null, figure('Still to pay, together', peso(totals.balance), { id: 'all-balance' }), figure('Of this past its due date', peso(totals.overdue), { id: 'all-overdue' }), figure('Not due yet', peso(totals.notDue))),
    h('div.note.space-below.no-max', { id: 'about-ages' },
      h('p.no-max', null, 'The days count from the due date. The steps of 30, 60 and 90 days are a choice of the school, and no rule of DepEd.'),
      h('p.no-max', null, 'Only what the family pays is here. What a voucher programme still owes the school is under Vouchers, and is never a reason to ask the family.')),
    h('div.scroll', null, node),
    left > 0 && h('p.actions.space-above.on-screen', null, h('span', { id: 'balance-part' }, `${list.items.length} of ${totalItems} shown. The totals are of all.`), button(`Show ${Math.min(left, PART)} more`, more, { id: 'more-balances' })),
  ];
}

export const balances = { id: 'balances', label: 'Balances', shows: me => me.can('read_statement_of_account') && me.reads('ledger-entry') && me.reads('learner'), draw };
