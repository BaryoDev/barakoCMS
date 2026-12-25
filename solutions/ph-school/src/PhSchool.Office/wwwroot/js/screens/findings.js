import { button, h, linkButton } from '../dom.js';
import { count, recordCode, shortDate } from '../words.js';
import { twoChildren } from './compared.js';

const GUID = /[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}/g;
// The answer names the records. An id is left where the role may not know the name.
const say = text => text?.replace(GUID, 'a record your role cannot see').replace(/\b\d{4}-\d{2}-\d{2}\b/g, shortDate).replace(/\bPHP (?=-?\d)/g, '₱');

const SEVERITIES = [
  ['Error', 'mistake', 'Do these first', 'The records contradict each other, or break a rule. An auditor would refuse these.'],
  ['Warning', 'warning', 'Then look at these', 'Each one may be right. A person has to look.'],
  ['Info', 'note', 'Good to know', 'Nothing to correct by itself. Some are dates to watch, or say what could not be checked.'],
];

const REGISTRAR = 'The registrar puts these right.';
// What belongs together for the person who puts it right, in the order in which it is best done: a bill for
// somebody who should not be on it comes before any amount.
const GROUPS = [
  { id: 'who', title: 'Who is on the bill', help: `Was this learner enrolled, and did they attend? ${REGISTRAR}`, codes: 'UNKNOWN-LEARNER NO-ENROLMENT NEVER-ATTENDED NO-ATTENDANCE-RECORD ATTENDANCE-STARTS-LATE ATTENDANCE-STOPS PRESENT-AFTER-LEAVING ATTENDANCE-NOT-POSSIBLE ENROLLED-AFTER-CUT-OFF LEFT-BEFORE-CUT-OFF LEFT-DATE-MISSING ENROLMENT-CANCELLED TWO-ENROLMENTS INFO-ENROLMENT-DATE-MISSING' },
  { id: 'twice', title: 'Billed twice, or mixed up with another child', help: REGISTRAR, codes: 'BILL-REPEATS MAYBE-ONE-BILL-TWICE BILLED-TWICE SAME-LRN SAME-CERTIFICATE PROBABLE-DUPLICATE MAYBE-SAME-CHILD BILLED-BY-TWO-SCHOOLS LRN-SWAPPED LRN-ON-ANOTHER-RECORD CERTIFICATE-ON-ANOTHER-GRANT INFO-OTHER-SCHOOLS' },
  { id: 'money', title: 'Money received from the programme', help: 'The cashier puts these right, under Vouchers, Billings, and on the account under Payments.', codes: 'MONEY-WITHOUT-CLAIM PAID-BILL-WITHOUT-LINES PAID-TOO-MUCH SENT-BACK-TOO-MUCH PAYMENT-DIVIDED PAID-LINE-CANCELLED PAID-SHORT PAYMENT-DIFFERS PAYMENT-INCOMPLETE PAID-BEFORE-BILLED NOT-MARKED-PAID INFO-PART-PAID INFO-PAYMENT-NOT-POSTED INFO-AWAITING-PAYMENT INFO-PAID-LATE' },
  { id: 'right', title: 'Whether the voucher covers this learner', help: REGISTRAR, codes: 'BEFORE-PROGRAMME-BEGAN NO-GRANT GRANT-ENDED TWO-GRANTS GRADE-DIFFERS GRADE-DOES-NOT-FOLLOW GRADE-NOT-COVERED TWO-PROGRAMMES REPEATER TRANSFEREE INFO-GRANT-AFTER-BILL INFO-LEFT-SAME-GRADE-LAST-YEAR INFO-FUNDS-TO-CONFIRM' },
  { id: 'amounts', title: 'Amounts billed, and what is on the account', help: 'The registrar corrects the bill, and the cashier the account.', codes: 'SCHOOL-YEAR-DIFFERS INSTALMENT-WRONG AMOUNT-NOT-POSSIBLE AMOUNT-DIFFERS AMOUNT-NOT-PUBLISHED ABOVE-CHARGES CHARGES-NOT-POSSIBLE NO-CHARGES CHARGES-NOT-LINKED INFO-BILLED-IN-PARTS NEVER-CREDITED CREDIT-VOIDED CREDIT-DIFFERS CREDIT-WITHOUT-GRANT INFO-CREDIT-NOT-POSTED' },
  { id: 'papers', title: 'Numbers, papers and dates', help: REGISTRAR, codes: 'LRN-MISSING LRN-MALFORMED LRN-DIFFERS BIRTH-DATE-NOT-POSSIBLE MANY-BORN-ON-ONE-DAY CERTIFICATE-DIFFERS DOCUMENTS-MISSING PAPER-AFTER-BILL DATE-NOT-POSSIBLE INFO-WAITING-FOR-PAPER INFO-PAPER-AFTER-CUT-OFF INFO-BILL-BEFORE-CUT-OFF' },
  { id: 'missing', title: 'Not billed yet, and the totals', help: REGISTRAR, codes: 'NOTHING-BILLED PROGRAMME-NOT-BILLED NOT-BILLED INSTALMENT-NOT-BILLED OVER-SLOTS SUMMARY-DIFFERS INFO-NO-BILLING-YET INFO-NO-SUMMARY' },
  { id: 'rules', title: 'Rules that are not settled', help: 'The principal enters them under School set-up when there is an official text.', codes: 'INFO-NOT-SUPPLIED INFO-RULE-UNKNOWN INFO-RULES-UNCONFIRMED' },
  { id: 'other', title: 'Other', help: null, codes: '' },
].map(g => ({ ...g, order: g.codes.split(' ') }));
const groupOf = f => GROUPS.find(g => g.order.includes(f.code.replace(/^VCH-/, ''))) ?? GROUPS.at(-1);

const AT_ONCE = 5;
const MOST_LINKS = 4;

function links(office, f, group) {
  const { me } = office;
  const known = f.records.filter(r => r.kind === 'Learner' && r.label);
  const accounts = ['money', 'amounts'].includes(group.id) && me.can('read_statement_of_account');
  if (!accounts && !(me.reads('learner') && me.reads('enrolment'))) return null;
  const bills = me.reads('billing-line') ? [...new Map(f.records.filter(r => r.kind === 'Billing').map(r => [r.id, r])).values()].slice(0, MOST_LINKS) : [];
  const here = bills.map(bill => linkButton(`Open ${bill.label ?? 'the bill'}`, () => office.go('vouchers', { part: 'billings', billing: bill.id })));
  const nameOf = r => known.some(x => x.id !== r.id && x.label === r.label) ? `${say(r.label)}, ${recordCode(r.id)}` : say(r.label);
  if (known.length <= MOST_LINKS) for (const r of known) here.push(linkButton(accounts ? `Open the account of ${nameOf(r)}` : `Open ${nameOf(r)}`, () => office.go(accounts ? 'payments' : 'learners', { learner: r.id })));
  return here.length > 0 && h('p.pair.on-screen', null, here);
}

const one = (office, f, group, again) => h(`article.finding.${f.severity}`, { 'data-code': f.code }, h('b', null, say(f.problem)),
  h('dl', null, h('dt', null, 'What it saw'), h('dd', null, say(f.evidence)), h('dt', null, 'What to do'), h('dd', null, say(f.action)),
    f.rule && [h('dt', null, 'Rule'), h('dd', null, `${f.rule.title}${f.rule.paragraph ? `, ${f.rule.paragraph}` : ''}`)]),
  links(office, f, group), again && twoChildren(office, f, again));

// One mistake is often made for many learners. The first few are shown, and paper gets them all.
function several(office, found, group, again) {
  const nodes = found.map(f => one(office, f, group, again));
  if (nodes.length <= AT_ONCE + 1) return nodes;
  const rest = h('div.folded', null, nodes.slice(AT_ONCE));
  const more = h('p.space-below.on-screen', null, button(`Show ${nodes.length - AT_ONCE} more like this`, () => { rest.classList.remove('folded'); more.remove(); rest.querySelector('button')?.focus(); }));
  return [nodes.slice(0, AT_ONCE), more, rest];
}

const together = (found, keyOf) => [...found.reduce((all, f) => all.set(keyOf(f), [...all.get(keyOf(f)) ?? [], f]), new Map()).entries()];

const idOf = (severity, group) => `found-${severity}-${group.id}`;

function overview(findings) {
  const rows = GROUPS.map(g => ({ g, found: findings.filter(f => groupOf(f) === g) })).filter(r => r.found.length);
  const jump = ({ g, found }) => () => {
    const first = SEVERITIES.find(([s]) => found.some(f => f.severity === s))[0];
    const heading = document.getElementById(idOf(first, g));
    heading.scrollIntoView();
    heading.focus({ preventScroll: true });
  };
  const said = (found, severity) => found.filter(f => f.severity === severity).length || '';
  return h('table.space-below', { id: 'overview' }, h('caption', null, 'What was found'),
    h('thead', null, h('tr', null, h('th', { scope: 'col' }, 'About'), ['Mistakes', 'To look at', 'Notes'].map(t => h('th.num', { scope: 'col' }, t)))),
    h('tbody', null, rows.map(r => h('tr', { 'data-group': r.g.id }, h('th', { scope: 'row' }, linkButton(r.g.title, jump(r))), SEVERITIES.map(([s]) => h('td.num', null, String(said(r.found, s))))))));
}

// `again` runs the check once more with some news, and is left out for a role that may not say that two learners are two children.
export function findingsOf(office, findings, again) {
  return [
    findings.length > AT_ONCE && overview(findings),
    SEVERITIES.map(([severity, , title, help]) => {
      const here = findings.filter(f => f.severity === severity);
      return here.length > 0 && h('section', { 'data-severity': severity }, h('h3', null, title), h('p.hint.space-below', null, help), GROUPS.map(g => {
        const found = here.filter(f => groupOf(f) === g).sort((a, b) => orderOf(g, a) - orderOf(g, b));
        return found.length > 0 && h('div.group-of', null, h('h4', { id: idOf(severity, g), tabindex: '-1' }, h('b', null, g.title), ` (${found.length})`), severity !== 'Info' && g.help && h('p.hint.space-below', null, g.help),
          together(found, f => f.code).map(([, same]) => several(office, same, g, again)));
      }));
    }),
  ];
}
const orderOf = (group, f) => group.order.indexOf(f.code.replace(/^VCH-/, ''));

export const countsOf = answer => SEVERITIES.map(([, word], i) => count([answer.errors, answer.warnings, answer.notes][i], word)).join(', ').replace(/, ([^,]*)$/, ' and $1');
