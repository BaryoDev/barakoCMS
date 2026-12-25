import { get } from '../api.js';
import { button, done, facts, figure, fill, h, linkButton, message, table, top } from '../dom.js';
import { recordList } from '../list.js';
import { everybody, kept, namesOf, staffMember, toldApart } from '../records.js';
import { byName, count, grade, peso, plainWords, shortDate, sumOf, today, yearName } from '../words.js';
import { mayCompare } from './compared.js';
import { countsOf, findingsOf } from './findings.js';
import { partButtons } from './parts.js';

const GUID = /[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}/g;

const NOTHING = 'Nothing to check yet: no billing lines for this school year.';
const saidOf = c => c.billingLines === 0 ? NOTHING
  : `Checked ${count(c.billingLines, 'billing line')} of ${count(c.billings, 'bill')} against ${count(c.enrolments, 'enrolment')}.`;

async function check(office) {
  const box = h('div', { id: 'check' });
  const day = h('input', { id: 'as-of', type: 'date', value: today(), onchange: e => { if (e.target.value) look(e.target.value); } });
  const compares = await mayCompare(office);
  async function look(asOf, news) {
    box.classList.add('busy');
    const answer = await get(`/api/schools/vouchers/check?schoolYear=${office.year.StartYear}&asOf=${asOf}`);
    const looked = answer.checked;
    box.classList.remove('busy');
    const found = answer.errors || looked.billingLines ? ` ${countsOf(answer)} on ${shortDate(answer.asOf)}.` : '';
    fill(box, news && h('div.space-below', null, done(news)), h(looked.billingLines ? 'p.space-below' : 'p.note.space-below', { role: 'status', id: 'check-counts' }, saidOf(looked), found), findingsOf(office, answer.findings, compares && (said => look(asOf, said))));
    if (news) box.querySelector('.done').focus();
  }
  await look(day.value);
  return [
    h('div.top', null, h('div', null, h('h3', null, 'Check the voucher records'), h('p', null, 'It compares the billings with the enrolments, attendance and accounts, and changes nothing.')),
      h('div.actions', null, h('div', null, h('label', { for: 'as-of' }, 'As of'), day), button('Print', () => window.print()))),
    box,
  ];
}

async function given(office) {
  const people = await everybody(office.year);
  const names = await toldApart(people.map(p => ({ id: p.enrolmentId, learner: p.learnerId, name: p.displayName })), office.me.reads('learner'));
  return recordList(office, {
    type: 'subsidy-grant', title: `Vouchers of ${yearName(office.year.StartYear)}`, one: 'a voucher', keep: g => names.has(g.Enrolment), sort: (a, b) => byName(names.get(a.Enrolment), names.get(b.Enrolment)),
    note: 'Add the voucher before the cashier charges the fees, so the account shows it.', editing: { labels: { Program: 'Short code of the programme' } },
    columns: [
      { label: 'Learner', cell: g => names.get(g.Enrolment) }, { label: 'Programme', cell: g => g.Program }, { label: 'Certificate', cell: g => g.CertificateNumber ?? 'None typed' },
      { label: 'Amount', num: true, cell: g => peso(g.Amount) }, { label: 'Status', cell: g => plainWords(g.Status) },
    ],
  });
}

async function billings(office, { billing }) {
  if (billing) return oneBilling(office, billing);
  return recordList(office, {
    type: 'billing-statement', title: `Billings of ${yearName(office.year.StartYear)}`, one: 'a billing', where: { SchoolYear: office.year.id }, editing: { fixed: { SchoolYear: office.year.id } }, sort: (a, b) => byName(a.Number, b.Number),
    columns: [
      { label: 'Billing', cell: b => linkButton(b.Number, () => office.go('vouchers', { part: 'billings', billing: b.id }), { 'data-billing': b.id }) }, { label: 'Programme', cell: b => b.Program },
      { label: 'Billed on', cell: b => shortDate(b.BilledOn) ?? 'Not yet' }, { label: 'Papers complete', cell: b => shortDate(b.DocumentsCompleteOn) ?? 'Not yet' }, { label: 'Paid on', cell: b => shortDate(b.PaidOn) ?? 'Not yet' },
    ],
  });
}

// The server writes the id of whoever corrected a line, and only its name says something to a person.
function correction(office, said) {
  const node = h('small', { 'data-before': '' }, `Before: ${said.replace(/, changed by [0-9a-f-]{36}/, '')}`);
  const id = said.match(GUID)?.[0];
  if (id && office.me.can('read_staff_list')) staffMember(id).then(p => { if (p) node.textContent = `Before: ${said.replace(GUID, p.displayName)}`; }, () => {});
  return node;
}

// A programme may pay a bill in parts. The line stays sent until the rest is there.
const isPart = l => l.Status === 'sent' && l.ReceivedAmount > 0 && l.ReceivedAmount < l.Amount;

async function oneBilling(office, id) {
  const back = h('p', null, linkButton('Back to all billings', () => office.go('vouchers', { part: 'billings' })));
  const bill = (await kept('billing-statement', { SchoolYear: office.year.id })).find(b => b.id === id);
  let nameOf;
  if (!bill) return [back, message('This billing is not in this school year', [])];
  return [
    back, facts([['Billing', bill.Number], ['Programme', bill.Program], ['Billed on', shortDate(bill.BilledOn)], ['Paid on', shortDate(bill.PaidOn) ?? 'Not yet']]),
    await recordList(office, {
      type: 'billing-line', title: 'Learners in it', one: 'a line', where: { Statement: id }, prepare: async rows => { nameOf = await namesOf(rows.map(l => l.Learner), office.me.reads('learner')); },
      editing: { fixed: { Statement: id }, leaveOut: ['ReceivedBefore'], onlyWhen: { CorrectionReason: l => l.Status === 'paid' }, labels: { CorrectionReason: 'Reason for the correction' }, hints: { ReceivedAmount: 'Everything that came in for this learner so far. For a first part, leave the status as sent, and type the new total when the rest comes.', CorrectionReason: 'Needed when the amount or the day received changes. Both stay on record.' } }, sort: (a, b) => byName(nameOf(a.Learner), nameOf(b.Learner)),
      note: 'The cashier writes here what was received, and posts the same money on the account of each learner under Payments.',
      columns: [
        { label: 'Learner', cell: l => nameOf(l.Learner) }, { label: 'Grade level', cell: l => grade(l.GradeLevel) }, { label: 'Billed', num: true, cell: l => peso(l.Amount) },
        { label: 'Status', cell: l => plainWords(l.Status) }, { label: 'Received', num: true, cell: l => [l.ReceivedAmount == null ? '' : peso(l.ReceivedAmount), isPart(l) && h('small', { 'data-to-come': '' }, `A first part. ${peso(sumOf([l.Amount, -l.ReceivedAmount]))} is still to come.`), l.ReceivedBefore?.split('\n').map(said => correction(office, said))] },

      ],
      more: rows => {
        const billed = rows.filter(r => r.Status !== 'cancelled');
        const received = sumOf(billed.map(r => r.ReceivedAmount ?? 0));
        return rows.length > 0 && h('p.space-above', { id: 'billed-total' }, `${count(billed.length, 'learner')}, together `, h('b', null, peso(sumOf(billed.map(r => r.Amount)))), '.', received > 0 && ` Received so far ${peso(received)}.`);
      },
    }),
    await recordList(office, {
      type: 'billing-summary-line', title: 'Summary sent with it', one: 'a summary line', where: { Statement: id }, editing: { fixed: { Statement: id } }, sort: (a, b) => a.GradeLevel - b.GradeLevel, note: 'Type what the paper says. The check compares it with the lines above.',
      columns: [{ label: 'Grade level', cell: s => grade(s.GradeLevel) }, { label: 'Learners', num: true, cell: s => String(s.Learners) }, { label: 'Total', num: true, cell: s => peso(s.Total) }],
    }),
  ];
}

async function owed(office) {
  const box = h('div', { id: 'owed' });
  const { StartsOn, EndsOn } = office.year;
  const now = today();
  const first = StartsOn && now < StartsOn ? EndsOn ?? now : now;
  const day = h('input', { id: 'as-of', type: 'date', value: first, onchange: e => { if (e.target.value) look(e.target.value); } });
  async function look(asOf) {
    const r = await get(`/api/schools/assistance?schoolYear=${office.year.StartYear}&asOf=${asOf}`);
    const names = await toldApart([...new Map(r.programs.flatMap(p => p.learners).map(l => [l.learnerId, { id: l.learnerId, name: l.displayName }])).values()], office.me.reads('learner'));
    fill(box, h('dl.figures', null, figure('Credited to learners', peso(r.total.credited), { id: 'credited' }), figure('Received', peso(r.total.received), { id: 'received' }), figure('Returned', peso(r.total.returned)), figure('Still owed to the school', peso(r.total.owes), { id: 'still-owed' })),
      r.programs.length === 0 && h('p.hint', null, 'No voucher is on any account up to this day.'),
      r.programs.map(p => h('section', null, table({ caption: `${p.name}: ${peso(p.total.owes)} still owed` }, [
        { label: 'Learner', cell: l => office.me.can('read_statement_of_account') ? linkButton(names.get(l.learnerId), () => office.go('payments', { learner: l.learnerId })) : names.get(l.learnerId) },
        { label: 'Credited', num: true, cell: l => peso(l.total.credited) }, { label: 'Received', num: true, cell: l => peso(l.total.received) }, { label: 'Returned', num: true, cell: l => peso(l.total.returned) }, { label: 'Still owed', num: true, cell: l => peso(l.total.owes) },
      ], p.learners))));
  }
  await look(first);
  return [
    h('div.top', null, h('div', null, h('h3', null, 'Money from the programmes'), h('p', null, 'What the programmes owe the school, from the learners\u2019 accounts. A programme that pays late never holds back a learner.')),
      h('div.actions', null, h('div', null, h('label', { for: 'as-of' }, 'Up to'), day), button('Print', () => window.print()))),
    box,
  ];
}

const PARTS = [
  { id: 'check', label: 'Check', shows: me => me.can('check_voucher_records'), draw: check },
  { id: 'given', label: 'Vouchers', shows: me => me.reads('subsidy-grant') && me.reads('learner') && me.reads('enrolment'), draw: given },
  { id: 'billings', label: 'Billings', shows: me => me.reads('billing-statement') && me.reads('billing-line') && me.reads('learner'), draw: billings },
  { id: 'owed', label: 'Money received', shows: me => me.can('read_assistance_record') && me.reads('learner'), draw: owed },
];

export const vouchers = {
  id: 'vouchers', label: 'Vouchers', shows: me => me.reads('school-year') && PARTS.some(p => p.shows(me)),
  async draw(office, more) {
    if (!office.year) return [top('Vouchers', 'There is no school year yet.')];
    const parts = PARTS.filter(p => p.shows(office.me));
    const open = parts.find(p => p.id === more.part) ?? parts[0];
    return [top('Vouchers', `The voucher records of ${yearName(office.year.StartYear)}.`), partButtons(office, 'vouchers', parts, open), h('div.stacked.wider', null, await open.draw(office, more))];
  },
};
