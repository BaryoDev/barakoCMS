import { Refused, get, post } from '../api.js';
import { button, done, figure, fill, flagNotes, h, linkButton, message, table, top } from '../dom.js';
import { form } from '../form.js';
import { all, calledOf, create, enrolmentsOf, forget, kept, learner } from '../records.js';
import { oddDay, ownNames, peso, plainWords, shortDate, today, yearName } from '../words.js';
import { learnerSearch } from './learners.js';

const METHODS = ['cash', 'cheque', 'bank transfer', 'e-wallet', 'card'].map(m => [m, plainWords(m)]);
const KINDS = { Charge: 'Charge', Discount: 'Discount', SubsidyCredit: 'Voucher or subsidy', Payment: 'Payment', Refund: 'Refund', Void: 'Void' };
// The day of the last entry in this session, since a cashier often types a pile of receipts of one day.
// A day that had to be asked about is not carried on, or one wrong year would go on every receipt after it.
let lastDay = null;
const dayToStart = office => lastDay && !oddDay(lastDay, office.year) ? lastDay : today();

const choose = async office => [
  top('Payments', 'Find the learner to see the account, post a payment or void one.'),
  learnerSearch(office, { onpick: r => office.go('payments', { learner: r.id }) }),
];

async function account(office, id) {
  const it = await learner(id);
  const back = h('p', null, linkButton('Back to finding a learner', () => office.go('payments')));
  if (!it) return [top('Account'), message('This learner is not in the records of your school', []), back];
  const box = h('div', { id: 'account' });
  const enrolments = (await enrolmentsOf(id, office.year.id)).filter(e => e.state !== 'Cancelled');
  const programmes = office.me.reads('voucher-programme') ? await kept('voucher-programme', { SchoolYear: office.year.id }) : [];
  const page = { office, id, name: await calledOf(id, office.year), box, enrolments, programmes, asOf: null };
  await drawAccount(page);
  return [back, box];
}

async function drawAccount(page, news, flags) {
  const { office, id, box, name } = page;
  const upTo = asOf => get(`/api/schools/learners/${id}/statement?schoolYear=${office.year.StartYear}&asOf=${asOf}`);
  let s = await upTo(page.asOf ?? today());
  // An entry can be dated ahead of today. The account is then shown up to that day, and says so.
  if (!page.asOf && s.lastEntryOn > s.asOf) s = await upTo(s.lastEntryOn);
  const voids = s.lines.some(l => l.kind === 'Void') ? (await Promise.all(page.enrolments.map(e => all('ledger-entry', { Enrolment: e.id, Kind: 'void' })))).flat() : [];
  const working = h('div', { id: 'working' });
  const redraw = (text, more) => drawAccount(page, text, more);
  fill(box,
    top(h('span.name', null, name), `Account for ${yearName(office.year.StartYear)}, up to ${shortDate(s.asOf)}`, h('div.actions', null,
      h('div.on-screen', null, h('label', { for: 'as-of' }, 'Show it up to'), h('input', { id: 'as-of', type: 'date', value: s.asOf, onchange: e => { if (e.target.value) { page.asOf = e.target.value; redraw(); } } })),
      button('Print', () => window.print(), { id: 'print' }))),
    figures(s, page),
    news && h('div.space-below', null, news), flagNotes(flags),
    office.me.can('post_to_school_ledger') && (page.enrolments.length ? actions(page, working, redraw) : h('p.note.space-below', null, 'This learner has no enrolment in this school year, so nothing can be posted. The registrar saves the application first.')),
    working,
    h('div.two', null, h('section', null, lines(page, s, voids, working, redraw)), h('section', null, dues(s))),
    s.flags.length > 0 && flagNotes(s.flags));
  if (news) { box.querySelector('.done')?.focus(); box.querySelector('.done')?.scrollIntoView({ block: 'nearest' }); }
}

const programmeNames = page => ownNames(page.programmes, p => p.Name, [p => p.Code]);
const programmeName = (page, code) => programmeNames(page).get(page.programmes.find(p => p.Code === code)?.id) ?? code;

const figures = (s, page) => [
  h('dl.figures', null,
    figure('The family owes', peso(Math.max(s.familyOwes, 0)), { id: 'family-owes' }),
    figure('Overdue for the family', peso(s.overdue), { id: 'overdue', class: s.overdue > 0 ? 'red' : null }),
    s.familyCredit > 0 && figure('Kept as credit', peso(s.familyCredit), { id: 'family-credit' }),
    s.programs.map(p => figure(`${programmeName(page, p.code)} owes the school`, peso(p.owes), { 'data-program': p.code })),
    s.familyOwesFromEarlierYears !== 0 && figure('From earlier years, family', peso(s.familyOwesFromEarlierYears)),
    s.subsidyOwesFromEarlierYears !== 0 && figure('From earlier years, programmes', peso(s.subsidyOwesFromEarlierYears))),
  s.dueDateNotDecided && h('p.note.space-below', null, `${peso(s.dueDateNotDecided.remaining)}: ${s.dueDateNotDecided.message}`),
  s.programs.some(p => p.owes > 0) && h('p.note.space-below.no-max', { id: 'never-held' }, 'The school waits for the programme, not for the family. An unpaid voucher never holds back enrolment, exams or the report card (RA 12327, section 14a).'),
];

function actions(page, working, redraw) {
  const open = make => () => { fill(working, make(unsure => unsure ? redraw(done('Look at the entries below first. The last one may be there already.')) : fill(working))); working.querySelector('input,select')?.focus(); };
  return h('div.actions.space-below', null,
    h('button.main', { type: 'button', id: 'pay', onclick: open(cancel => payForm(page, redraw, cancel)) }, 'Post a payment'),
    button('Add a discount, refund or extra charge', open(cancel => otherForm(page, redraw, cancel)), { id: 'other' }));
}

const enrolmentField = page => page.enrolments.length > 1 && {
  name: 'enrolment', label: 'For which enrolment', type: 'choice', required: true, options: page.enrolments.map(e => [e.id, `${plainWords(e.state)}${e.EnrolledOn ? `, ${shortDate(e.EnrolledOn)}` : ''}`]),
};

const programField = (page, label, family) => page.programmes.length > 0 && {
  name: 'program', label, type: 'choice', required: true, value: 'family', options: [['family', family], ...page.programmes.map(p => [p.Code, programmeNames(page).get(p.id)])],
};

function payForm(page, redraw, cancel) {
  const { office } = page;
  const warning = h('div');
  let agreed = null;
  const node = form({
    fields: [
      enrolmentField(page),
      { name: 'amount', label: 'Amount in pesos', type: 'money', required: true },
      { name: 'paidOn', label: 'Paid on', type: 'date', value: dayToStart(office), within: office.year, required: true },
      { name: 'receiptNumber', label: 'Receipt number', max: 120, hint: 'As printed on your receipt. Left empty, the payment goes by its own number.' },
      { name: 'method', label: 'How it was paid', type: 'choice', options: METHODS, value: 'cash', required: true },
      programField(page, 'Who paid', 'The family'),
      { name: 'description', label: 'Note', max: 500 },
    ],
    action: 'Post the payment', cancel,
    onedit: values => { if (values.receiptNumber.trim() !== agreed) { agreed = null; fill(warning); } },
    async save({ enrolment, program, ...payment }, key) {
      const number = payment.receiptNumber;
      let posted;
      try {
        posted = await post(`/api/schools/enrolments/${enrolment ?? page.enrolments[0].id}/payments`, { ...payment, ...(program && program !== 'family' && { program }), ...(number && agreed === number && { acceptUsedReceipt: true }) }, key);
      } catch (problem) {
        if (!(problem instanceof Refused) || problem.answer?.code !== 'ledger.receipt.used') throw problem;
        warn(number, problem.answer.usedBy);
        return 'stay';
      }
      forget('ledger-entry');
      lastDay = payment.paidOn;
      page.asOf = page.asOf && page.asOf < payment.paidOn ? payment.paidOn : page.asOf;
      return () => redraw(done(h('p', { id: 'posted' }, h('b', null, `${peso(payment.amount)} is posted.`), ` Its number is ${posted.number}.`)), posted.flags);
    },
  });

  function warn(number, usedBy) {
    const note = h('div.message.space-above', { id: 'receipt-used', role: 'alert', tabindex: '-1' },
      h('p', null, h('b', null, `Receipt number ${number} is already used.`), ' Nothing is posted yet.'), h('ul', null, usedBy.map(p => h('li', null, `${peso(p.amount)} on ${shortDate(p.date)}`))),
      h('p', null, 'Post it with this number only when one receipt covers both, such as for two children of one family.'),
      h('p.actions.space-above', null,
        button('Change the number', () => { fill(warning); node.box('receiptNumber').focus(); node.box('receiptNumber').select(); }),
        button('Post it with this number', () => { agreed = number; fill(warning); node.requestSubmit(); }, { id: 'post-anyway' })));
    fill(warning, note);
    note.focus();
  }

  return h('div.panel.open', null, h('h3', null, 'Post a payment'), node, warning);
}

function otherForm(page, redraw, cancel) {
  const node = form({
    fields: [
      enrolmentField(page),
      { name: 'Kind', label: 'Kind of entry', type: 'choice', required: true, options: [['discount', 'Discount for the family'], ['refund', 'Refund, money given back'], ['charge', 'Extra charge']] },
      { name: 'Amount', label: 'Amount in pesos', type: 'money', required: true },
      { name: 'EntryDate', label: 'Date', type: 'date', value: dayToStart(page.office), within: page.office.year, required: true },
      { name: 'ReferenceNumber', label: 'Reference number', max: 120, required: true, hint: 'The number of the paper that approves it.' },
      programField(page, 'For whom', 'The family'),
      { name: 'Description', label: 'What it is for', max: 500, required: true },
    ],
    action: 'Post it', cancel,
    async save({ enrolment, program, ...entry }, key) {
      const where = enrolment ?? page.enrolments[0].id;
      const payer = program && program !== 'family' ? program : undefined;
      const answer = entry.Kind === 'refund'
        ? await post(`/api/schools/enrolments/${where}/refunds`, { amount: entry.Amount, refundedOn: entry.EntryDate, reason: entry.Description, referenceNumber: entry.ReferenceNumber, program: payer }, key)
        : void await create('ledger-entry', { Enrolment: where, ...entry, Program: payer }, key);
      lastDay = entry.EntryDate;
      return () => redraw(done(`The ${entry.Kind} of ${peso(entry.Amount)} is posted.`), answer?.flags);
    },
  });
  return h('div.panel.open', null, h('h3', null, 'Discount, refund or extra charge'), node);
}

function voidForm(office, line, redraw, cancel) {
  const node = form({
    fields: [
      { name: 'voidedOn', label: 'Voided on', type: 'date', value: dayToStart(office), within: office.year, required: true },
      { name: 'reason', label: 'Reason', type: 'long', required: true, max: 500, hint: 'An auditor reads this. Do not write private things about the child.' },
    ],
    action: `Void ${peso(line.amount)}`, cancel,
    async save(values, key) {
      const answer = await post(`/api/schools/ledger/${line.entryId}/void`, values, key);
      forget('ledger-entry');
      return () => redraw(done(`${KINDS[line.kind]} ${line.reference} is voided. It stays in the list, crossed out.`), answer.flags);
    },
  });
  return h('div.panel.open', null, h('h3', null, `Void ${KINDS[line.kind].toLowerCase()} ${line.reference}`), h('p.space-below', null, `${peso(line.amount)} of ${shortDate(line.date)}. A posted entry is never erased. This adds a second entry that takes it back.`), node);
}

function lines(page, s, voids, working, redraw) {
  const reasons = new Map(voids.map(e => [e.id, e.Reason]));
  const mayVoid = page.office.me.can('post_to_school_ledger');
  const bySubsidy = s.lines.some(l => l.subsidyEffect !== 0);
  return table({ id: 'lines', caption: 'Every entry', empty: 'Nothing is on this account yet. The fees come first, under Charge fees.' }, [
    { label: 'Entry', cell: l => [h('span.cross', null, KINDS[l.kind] ?? l.kind), h('small', null, [shortDate(l.date), l.reference, l.description, reasons.get(l.entryId)].filter(Boolean).join(', ')), l.isVoided && h('small.red', null, 'Voided')] },
    { label: 'Family', num: true, cell: l => l.familyEffect === 0 ? '' : h('span.cross', null, peso(l.familyEffect)) },
    ...(bySubsidy ? [{ label: 'Programme', num: true, cell: l => l.subsidyEffect === 0 ? '' : h('span.cross', null, peso(l.subsidyEffect)) }] : []),
    { label: 'Family owes', num: true, cell: l => peso(l.familyBalance) },
    ...(mayVoid ? [{ label: '', cell: l => !l.isVoided && l.kind !== 'Void' && linkButton('Void', () => {
      fill(working, voidForm(page.office, l, redraw, unsure => unsure ? redraw() : fill(working)));
      working.scrollIntoView({ block: 'nearest' });
      working.querySelector('textarea').focus();
    }, { 'data-void': l.entryId, 'aria-label': `Void ${KINDS[l.kind]} ${l.reference}` }) }] : []),
  ], s.lines.map(l => ({ ...l, off: l.isVoided })));
}

const dues = s => table({ id: 'dues', caption: 'Still to pay by date', empty: 'Nothing is waiting to be paid.' }, [
  { label: 'Due on', cell: d => [shortDate(d.dueOn), d.dueOn < s.asOf && h('small.red', null, 'Overdue')] },
  { label: 'Still to pay', num: true, cell: d => peso(d.remaining) },
], s.dues.filter(d => d.remaining > 0));

export const payments = {
  id: 'payments', label: 'Payments', shows: me => me.can('read_statement_of_account') && me.reads('learner'),
  draw: (office, { learner }) => !office.year ? [top('Payments', 'There is no school year yet. The principal or registrar adds it.')] : learner ? account(office, learner) : choose(office),
};
