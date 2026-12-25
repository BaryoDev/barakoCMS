import { html, Screen, Button, Dialog, Facts, KeyFigure, KeyFigures, Loading, Notice, Panel, Columns, Row, Stack, StatusTag, Tabs, useAction, useLoad, useKept, useState, dec, showDate, today, money, qty } from '../../../shell/kit.mjs';
import { budgetVsActual, contractLedger, estimateList, projectSummary } from '../reports.mjs';
import { Bar, COST_KINDS, ENTRY_KINDS, EstimateTag, ListTable, MEANS, NotHere, ProjectTag, Steps, estimateState, isMine, percentOf } from './common.mjs';
import { BudgetTable } from './budget.mjs';
import { CostList } from './cost-list.mjs';
import { AdvanceDialog, CollectDialog, CompleteDialog, GiveBackDialog, useProjectSteps } from './project-dialogs.mjs';
import { NewEstimate } from './estimate-form.mjs';
import { StatementPaper, hasStatement } from './statement.mjs';

async function readProject(store, id) {
  const entry = id ? await store.get(id) : null;
  if (!entry) return { isMissing: true };
  const [summary, ledger, estimates, budget] = await Promise.all([projectSummary(store, { project: id }), contractLedger(store, { project: id }), estimateList(store, { project: id }), budgetVsActual(store, { project: id })]);
  const { contract, advance } = summary.position;
  const agreed = dec(contract).mul(dec(entry.data.AdvanceRate ?? 0)).round(2).sub(dec(advance));
  return { terms: entry.data, summary, ledger, estimates: estimates.rows, budget, agreed: agreed.cmp(0) > 0 ? agreed : null };
}

/** Nothing is owed, held or still to be taken back. Work that was never billed does not stop the owner, who is asked about it. */
const canClose = ({ state, position }, store) => state === 'Completed' && position.owed === 0 && position.retentionHeld === 0 && position.advanceLeft === 0 && store.can('transition', 'project', 'Close');

/** The one thing that comes next on this project: { label, go }. */
function nextStep({ data, navigate, show, steps, store }) {
  const { summary, estimates } = data;
  const quotation = estimates.filter((row) => row.kind === 'Contract' && ['Draft', 'Sent'].includes(row.state)).at(-1);
  if (summary.state === 'Bidding') return quotation ? { label: quotation.state === 'Draft' ? 'Finish the quotation' : 'Open the quotation', go: () => navigate('construction-estimate', { id: quotation.id }) } : isMine(store, 'estimate') && { label: 'Make the quotation', go: () => show('quotation') };
  if (!isMine(store, 'projectEntry')) return ['Ongoing', 'Completed'].includes(summary.state) && { label: 'Post costs', go: () => navigate('construction-costs', { id: summary.id }) };
  if (summary.state === 'Ongoing') return { label: 'Bill the work done', go: () => navigate('construction-bill', { id: summary.id }) };
  if (summary.state !== 'Completed') return null;
  // Releasing the retention ends the billing, so what is not billed yet comes first.
  if (summary.unbilled > 0 && summary.position.released === 0) return { label: 'Bill the rest of the work', go: () => navigate('construction-bill', { id: summary.id }) };
  if (summary.position.retentionHeld > 0) return { label: 'Release the retention', go: steps.release(summary) };
  if (summary.overpaid > 0) return { label: 'Give money back', go: () => show('give-back') };
  if (summary.position.owed > 0) return { label: 'Record a payment', go: () => show('collect') };
  return canClose(summary, store) && { label: 'Close the project', go: steps.close(summary) };
}

/** After a variation order that takes work off, the client may have paid more than the work that is left. */
function OverpaidNotice({ summary: { overpaid, unbilled, state, position }, may, show }) {
  if (!['Ongoing', 'Completed'].includes(state) || !(overpaid > 0)) return null;
  const isUndone = state === 'Completed' && unbilled > 0 && position.released === 0;
  return html`<${Notice} tone="wait" title=${`The client was billed ${money(overpaid, { currency: true })} too much`} action=${may && html`<${Button} onClick=${() => show('give-back')}>Give it back<//>`}>
    ${isUndone ? `${money(unbilled, { currency: true })} of the contract is not billed yet. Bill it first if that work was done: the advance pays for it. Give back only what is left.`
    : 'The advance is more than the work still to bill and the retention together. Give the difference back to the client before the project is closed.'}<//>`;
}

/** A year typed wrong in an earlier edition. Such an entry is in no report of today, and a payment of today cannot be for it. */
function AheadNotice({ rows }) {
  const ahead = rows.filter((row) => row.date > today() && !row.cancelledBy && !row.cancels && !changesContract(row));
  if (ahead.length === 0) return null;
  return html`<${Notice} tone="wait" title="A date here is still to come">${ahead.map((row) => `${row.number} is dated ${showDate(row.date)}`).join(', ')}. Cancel it from the billings, the newest first, and enter it again with the right date.<//>`;
}

function OtherSteps({ data, next, navigate, show, steps, store }) {
  const { state, position, id } = data.summary;
  const working = ['Ongoing', 'Completed'].includes(state);
  const may = isMine(store, 'projectEntry');
  const isNext = (label) => next?.label === label;
  return html`
    ${working && may && position.owed > 0 && !isNext('Record a payment') && html`<${Button} onClick=${() => show('collect')}>Record a payment<//>`}
    ${working && isMine(store, 'projectCost') && !isNext('Post costs') && html`<${Button} onClick=${() => navigate('construction-costs', { id })}>Post costs<//>`}
    ${state === 'Ongoing' && may && data.agreed && html`<${Button} onClick=${() => show('advance')}>Bill the advance<//>`}
    ${state === 'Ongoing' && store.can('transition', 'project', 'Complete') && html`<${Button} onClick=${() => show('complete')}>Work is finished<//>`}
    ${state === 'Completed' && may && position.retentionHeld > 0 && !isNext('Release the retention') && html`<${Button} onClick=${steps.release(data.summary)}>Release the retention<//>`}
    ${canClose(data.summary, store) && !isNext('Close the project') && html`<${Button} onClick=${steps.close(data.summary)}>Close the project<//>`}
    ${state === 'Closed' && store.can('transition', 'project', 'Reopen') && html`<${Button} onClick=${steps.reopen}>Open it again<//>`}
    ${state === 'Completed' && store.can('transition', 'project', 'Resume') && html`<${Button} onClick=${steps.resume}>Go on with the work<//>`}
    ${state === 'Bidding' && store.can('transition', 'project', 'Lose') && html`<${Button} onClick=${steps.lose}>Bid not won<//>`}`;
}

const positionRows = ({ position, percentBilled, overpaid }) => [
  { label: 'Contract with variation orders', value: position.contract }, { label: 'Billed for work done', note: `${qty(percentBilled)}% of the contract${position.vat ? ', VAT included' : ''}`, value: position.billed },
  { label: 'Retention held by the client', note: 'Paid after the work is finished', value: position.retentionHeld }, position.advance > 0 && { label: 'Advance received or billed', value: position.advance },
  position.advance > 0 && { label: 'Advance still to be taken back', note: 'From the next billings', value: position.advanceLeft }, { label: 'Collected', value: position.collected }, position.withheld > 0 && { label: 'Tax withheld by the client', value: position.withheld },
  { label: 'The client owes now', value: position.owed, strong: true }, overpaid > 0 && { label: 'To give back to the client', note: 'Billed above the contract', value: overpaid },
];

const costRows = ({ cost, budget, costByKind, incomeSoFar, marginSoFar, position }) => [
  { label: 'Budget', value: budget }, ...Object.entries(COST_KINDS).filter(([kind]) => costByKind[kind]).map(([kind, label]) => ({ label, value: costByKind[kind] })), { label: 'Spent so far', value: cost, strong: true },
  { label: position.vat ? 'Billed so far, without VAT' : 'Billed so far', value: incomeSoFar }, { label: marginSoFar < 0 ? 'Spent more than billed' : 'Left after costs', value: Math.abs(marginSoFar), strong: true },
];

function Overview({ data }) {
  const { summary, terms } = data;
  const dates = [['Client', summary.client], ['Place', summary.location], ['Work', terms.Scope], ['Contract signed', showDate(terms.ContractDate)], ['Started', showDate(summary.startDate)], [summary.completedOn ? 'Finished' : 'Should be finished by', showDate(summary.completedOn || summary.targetDate)],
    terms.RetentionRate !== undefined && ['Retention', `${percentOf(terms.RetentionRate)}%`], terms.AdvanceRate > 0 && ['Advance', `${percentOf(terms.AdvanceRate)}%`], terms.EndReason && ['Reason', terms.EndReason]];
  return html`<${Stack}>
    ${summary.state !== 'Bidding' && summary.state !== 'Lost' && html`<${Columns} min=${340}>
      <${Panel} title="With the client"><${Steps} label="With the client" rows=${positionRows(summary)} /><//>
      <${Panel} title="Cost"><${Stack}><${Bar} part=${summary.cost} whole=${summary.budget} /><${Steps} label="Cost" rows=${costRows(summary)} /><//><//>
    <//>`}
    <${Panel} title="About the project"><${Facts} items=${dates.filter((row) => row && row[1])} /><//>
  <//>`;
}

const some = (value) => value || null;
const changesContract = (row) => ['Contract', 'Variation'].includes(row.kind);
const whatIt = (row) => (changesContract(row) ? `${ENTRY_KINDS[row.kind]}: ${row.description}, ${money(row.contractChange)}` : ['Collection', 'Return'].includes(row.kind) ? [ENTRY_KINDS[row.kind], MEANS[row.method]].filter(Boolean).join(', ') : row.description || ENTRY_KINDS[row.kind]);
const entryColumns = [
  { key: 'description', title: 'What', wrap: true, value: (row) => `${whatIt(row)}, ${row.number}`, render: (row) => html`${whatIt(row)}${row.cancelledBy && html` <${StatusTag}>Cancelled<//>`}<br /><span class="hint">${row.number}</span>` }, { key: 'date', title: 'Date', type: 'date' },
  { key: 'gross', title: 'Work billed', type: 'money', value: (row) => some(row.gross), total: true }, { key: 'netBilled', title: 'To pay', type: 'money', value: (row) => some(row.netBilled), total: true },
  { key: 'collected', title: 'Paid', type: 'money', total: true, value: (row) => (row.collected || row.withheld ? dec(row.collected).add(dec(row.withheld)) : null) }, { key: 'owed', title: 'Owed after', type: 'money', sort: false },
];

/** One billing or payment: its amounts, its paper, and the way to take it back. */
function EntryDialog({ row, print, steps, may, act, onClose }) {
  const canCancel = may && !row.cancelledBy && !row.cancels && !changesContract(row);
  const amounts = [
    [row.vat ? 'Work billed, with VAT' : 'Work billed', row.gross], ['VAT in it', row.vat], ['Retention', row.retention], ['Advance taken back', row.recovery], [row.kind === 'Return' ? 'Taken off what the client pays' : 'To pay', row.netBilled], [row.kind === 'Return' ? 'Paid out' : 'Received', row.kind === 'Return' ? -row.collected : row.collected], ['Tax withheld by the client', row.withheld], ['The contract changes by', row.contractChange],
  ].filter(([, value]) => value).map(([label, value]) => [label, money(value)]);
  const footer = html`${canCancel && html`<${Button} danger busy=${act.busy} onClick=${async () => { await steps.cancel(row)(); onClose(); }}>Cancel this ${['Collection', 'Return'].includes(row.kind) ? 'payment' : 'billing'}<//>`}${hasStatement(row.kind) && html`<${Button} main icon="print" onClick=${() => print(row.id)}>Print the statement<//>`}`;
  return html`<${Dialog} open title=${row.number} onClose=${onClose} footer=${(canCancel || hasStatement(row.kind)) && footer}><${Stack}>
    ${row.cancelledBy && html`<${Notice} tone="wait">This entry was cancelled. A later entry takes it back.<//>`}
    <${Facts} items=${[['What', whatIt(row)], ['Date', showDate(row.date)], row.reference && ['Cheque or reference number', row.reference], ...amounts].filter(Boolean)} />
  <//><//>`;
}

function Billings({ data, steps, print, store, act }) {
  const [shown, setShown] = useState('');
  const may = ['Ongoing', 'Completed'].includes(data.summary.state) && isMine(store, 'projectEntry');
  const row = data.ledger.rows.find((entry) => entry.id === shown);
  return html`<${ListTable} file=${`billings-${data.summary.number}`} caption="Billings and payments" columns=${entryColumns} rows=${data.ledger.rows} capped=${data.ledger.capped} onOpen=${(entry) => setShown(entry.id)} empty=${{ title: 'Nothing billed yet', body: 'Billing starts when the client accepts the quotation.' }} />
    ${row && html`<${EntryDialog} ...${{ row, print, steps, may, act }} onClose=${() => setShown('')} />`}`;
}

const estimateColumns = [
  { key: 'title', title: 'Title', wrap: true }, { key: 'number', title: 'Number' }, { key: 'date', title: 'Date', type: 'date' }, { key: 'state', title: 'Status', value: (row) => estimateState(row.state), render: EstimateTag }, { key: 'total', title: 'Amount', type: 'money' },
];

function Estimates({ data, navigate, show, store }) {
  const isReleased = data.summary.position.released > 0;
  const mayAdd = data.summary.state === 'Ongoing' && isMine(store, 'estimate') && !isReleased;
  return html`<${Stack}>
    ${data.summary.state === 'Ongoing' && isReleased && html`<${Notice}>The retention was already released, so nothing more can be billed here. Start a new project for extra work, or cancel the release first.<//>`}
    ${mayAdd && html`<${Row}><${Button} icon="plus" onClick=${() => show('variation')}>New variation order<//><span class="hint">For work added to or taken off the contract.</span><//>`}
    <${ListTable} file=${`quotations-${data.summary.number}`} caption="Quotations and variation orders" columns=${estimateColumns} rows=${data.estimates} onOpen=${(row) => navigate('construction-estimate', { id: row.id })} empty=${{ title: 'No quotation yet', body: 'Make the quotation to give the client a price.' }} />
  <//>`;
}

export function ProjectScreen({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readProject(store, params.id), [store, params.id]);
  if (!read.value) return html`<${Screen} title="Project"><${Loading} of=${read}>${() => null}<//><//>`;
  if (read.value.isMissing) return html`<${NotHere} title="Project" what="project" navigate=${navigate} />`;
  return html`<${ProjectPage} ...${{ store, ctx, run, navigate }} data=${read.value} first=${params.tab} />`;
}

function ProjectPage({ store, ctx, run, navigate, data, first }) {
  const { summary } = data;
  const [tab, setTab] = useKept('tab', first ?? 'overview');
  const [asking, show] = useState('');
  const [printing, print] = useState('');
  const act = useAction();
  const steps = useProjectSteps({ run, project: summary, act });
  const next = nextStep({ data, navigate, show, steps, store });
  const hide = () => show('');
  const { position } = summary;
  const tabs = [{ id: 'overview', title: 'Overview' }, { id: 'billings', title: 'Billings', count: data.ledger.rows.length }, { id: 'budget', title: 'Budget' }, { id: 'costs', title: 'Costs' }, { id: 'estimates', title: 'Quotations', count: data.estimates.length }];
  const given = { store, ctx, run, project: summary, onClose: hide };
  return html`<${Screen} title=${summary.name} sub=${html`${[summary.number, summary.client].filter(Boolean).join(', ')} <${ProjectTag} state=${summary.state} />`}
    main=${next && html`<${Button} main big busy=${act.busy} onClick=${next.go}>${next.label}<//>`} more=${html`<${OtherSteps} ...${{ data, next, navigate, show, steps, store }} />`}>
    ${data.ledger.capped && html`<${Notice} tone="wait">This project has more entries than can be read at once, so the figures are not complete.<//>`}
    <${AheadNotice} rows=${data.ledger.rows} />
    <${OverpaidNotice} ...${{ summary, show }} may=${isMine(store, 'projectEntry')} />
    ${!['Bidding', 'Lost'].includes(summary.state) && html`<${KeyFigures} label="The project in short">
      <${KeyFigure} label="Contract" type="money" value=${position.contract} /><${KeyFigure} label="Billed" type="money" value=${position.billed} note=${`${qty(summary.percentBilled)}% of the contract`} />
      <${KeyFigure} label="Collected" type="money" value=${position.collected} /><${KeyFigure} label="The client owes" type="money" value=${position.owed} tone=${position.owed > 0 ? 'wait' : undefined} />
    <//>`}
    <${Tabs} label="Parts of the project" value=${tab} onValue=${setTab} tabs=${tabs}>
      ${tab === 'overview' && html`<${Overview} data=${data} />`}
      ${tab === 'billings' && html`<${Billings} ...${{ data, steps, print, store, act }} />`}
      ${tab === 'budget' && html`<${BudgetTable} value=${data.budget} file=${`budget-${summary.number}`} />`}
      ${tab === 'costs' && html`<${CostList} ...${{ store, run }} project=${summary.id} file=${`costs-${summary.number}`} />`}
      ${tab === 'estimates' && html`<${Estimates} ...${{ data, navigate, show, store }} />`}
    <//>
    ${asking === 'collect' && html`<${CollectDialog} ...${given} owed=${position.owed} />`}
    ${asking === 'advance' && html`<${AdvanceDialog} ...${given} agreed=${data.agreed} />`}
    ${asking === 'give-back' && html`<${GiveBackDialog} ...${given} overpaid=${summary.overpaid} owed=${position.owed} />`}
    ${asking === 'complete' && html`<${CompleteDialog} ...${given} />`}
    ${['quotation', 'variation'].includes(asking) && html`<${NewEstimate} ...${given} kind=${asking === 'variation' ? 'Variation' : 'Contract'} from=${data.estimates} onSaved=${(id) => navigate('construction-estimate', { id })} />`}
    ${printing && html`<${StatementPaper} ...${{ store, ctx }} entry=${printing} onClose=${() => print('')} />`}
  <//>`;
}
