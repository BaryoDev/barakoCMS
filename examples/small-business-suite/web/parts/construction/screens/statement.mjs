import { html, SheetRows, SheetTable, Loading, Dialog, useLoad, showDate, money } from '../../../shell/kit.mjs';
import { billingStatement } from '../reports.mjs';
import { Paper, Signatures, percentOf } from './common.mjs';

const TITLES = { Progress: 'Progress billing statement', Advance: 'Statement of advance payment', Release: 'Statement of retention' };
export const hasStatement = (kind) => kind in TITLES;

const itemColumns = [
  { key: 'itemNo', title: 'Item' }, { key: 'description', title: 'Work' }, { key: 'contractAmount', title: 'Contract', type: 'money', total: true }, { key: 'percent', title: 'Done %', type: 'number' },
  { key: 'toDate', title: 'To date', type: 'money', total: true }, { key: 'before', title: 'Billed before', type: 'money', total: true }, { key: 'thisBilling', title: 'This billing', type: 'money', total: true },
];
const less = (value) => (value ? `-${money(value)}` : money(0));

/** From the work done to what the client pays, the same lines on the screen and on the paper. */
export const amountRows = (data) => [
  { label: 'Work done to date', value: data.toDate }, { label: 'Less billed before', value: -data.previous }, { label: 'This billing', note: data.vat ? 'VAT included' : undefined, value: data.gross, strong: true },
  { label: `Less retention, ${percentOf(data.retentionRate)}%`, note: 'Held by the client until the work is finished', value: -data.retention }, { label: 'Less advance recovered', note: 'Part of the advance payment, already received', value: -data.recovery },
  { label: 'The client pays now', value: data.netBilled, strong: true },
];

function Progress({ data }) {
  const rows = [
    ['Work done to date', money(data.toDate)], ['Less billed before', less(data.previous)], [data.vat ? 'This billing, VAT included' : 'This billing', money(data.gross), 'strong'],
    ...(data.vat ? [['Of this, without VAT', money(data.netOfVat), 'note'], ['Of this, VAT', money(data.vat), 'note']] : []),
    [`Less retention, ${percentOf(data.retentionRate)}%`, less(data.retention)], ['Less advance recovered', less(data.recovery)], ['Amount to pay', money(data.netBilled), 'strong'],
    ['Contract with variation orders', money(data.contract), 'note'], ['Billed to date', `${data.percentOfContract}%`, 'note'], ['Retention held to date', money(data.retentionHeld), 'note'], ['Advance left to recover', money(data.advanceLeft), 'note'],
  ];
  return html`<${SheetTable} columns=${itemColumns} rows=${data.items} /><${SheetRows} rows=${rows} />`;
}

const Simple = ({ data }) => html`<${SheetRows} rows=${[
  ['Contract with variation orders', money(data.contract)], [data.description, money(data.advance || data.release)], ...(data.recovery ? [['Less advance recovered', less(data.recovery)]] : []), ['Amount to pay', money(data.netBilled), 'strong'],
]} />`;

/** The paper that goes to the client with a billing. */
export function StatementPaper({ store, ctx, entry, onClose }) {
  const read = useLoad(() => billingStatement(store, { entry }), [store, entry]);
  const data = read.value;
  if (!data) return html`<${Dialog} open title="Statement" size="small" onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  return html`<${Paper} ...${{ store, ctx, onClose }} name="billing-statement" title=${TITLES[data.kind] ?? 'Statement'} number=${data.number}>
    <${SheetRows} rows=${[['Date', showDate(data.date)], ['Client', data.project.client], ['Project', data.project.name], data.project.location && ['Place', data.project.location], ['For', data.description]]} />
    ${data.kind === 'Progress' ? html`<${Progress} data=${data} />` : html`<${Simple} data=${data} />`}
    <${SheetRows} rows=${[['Number of the registered sales document, if one was given', '____________________']]} />
    <${Signatures} names=${['Prepared by', 'Work checked by the client']} />
  <//>`;
}
