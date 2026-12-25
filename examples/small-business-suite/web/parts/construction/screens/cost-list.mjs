import { html, Button, Dialog, Facts, Loading, Notice, Stack, StatusTag, useAction, useConfirm, useLoad, useState, showDate, today, qty } from '../../../shell/kit.mjs';
import { readSuppliers } from '../../inventory/screens/data.mjs';
import { mayReverse, reverseCost } from '../commands.mjs';
import { whoIsOwed } from '../on-account.mjs';
import { costLedger } from '../reports.mjs';
import { COST_KINDS, ListTable, PAID_FROM, isMine, php } from './common.mjs';
import { NameSupplier } from './unnamed.mjs';

const hasVat = (rows) => rows.some((row) => row.inputVat !== 0);
export const costColumns = (rows) => [
  { key: 'description', title: 'What', wrap: true, render: (row) => html`${row.description}${row.isReversed && html` <${StatusTag}>Reversed<//>`}` }, { key: 'date', title: 'Date', type: 'date' }, { key: 'kind', title: 'Kind', value: (row) => COST_KINDS[row.kind] },
  { key: 'party', title: 'From or by' }, { key: 'qty', title: 'Quantity', type: 'qty', render: (row) => `${qty(row.qty)} ${row.unit}` }, { key: 'cost', title: hasVat(rows) ? 'Cost without VAT' : 'Cost', type: 'money', total: true }, { key: 'paid', title: 'Paid or owed', type: 'money', total: true },
];

export function CostDialog({ store, ctx, run, row, onClose }) {
  const ask = useConfirm();
  const act = useAction();
  const undo = async () => {
    const yes = await ask({ title: 'Take this cost back?', body: `${row.description}, ${php(row.paid)}. The opposite is posted ${row.date > today() ? 'on the same date' : 'today'} and both stay in the list.`, confirmLabel: 'Take it back', danger: true, reason: 'What was wrong?' });
    if (yes) await act.go(async () => { await run(reverseCost, { cost: row.id, reason: yes.reason }, { saved: { title: `${row.description} is taken back`, detail: 'Post the right cost now if there is one.' } }); onClose(); });
  };
  const canUndo = isMine(store, 'projectCost') && !row.isReversal && !row.isReversed;
  const may = useLoad(() => canUndo && mayReverse(store, { user: store.user }, { EnteredBy: row.enteredBy }), [store, row.id]);
  const mayUndo = canUndo && may.value;
  const [naming, setNaming] = useState(false);
  const isOwed = row.paidFrom === 'Payable' && !row.isReversal;
  const owed = useLoad(async () => {
    if (!isOwed) return null;
    const to = await whoIsOwed(store, row.id);
    return { to, open: to ? null : (await readSuppliers(store, ctx)).unnamed.bills.find((bill) => bill.id === row.id && bill.paid === 0) };
  }, [store, row.id]).value;
  if (naming) return html`<${NameSupplier} ...${{ store, ctx, run, onClose }} bill=${owed.open} />`;
  return html`<${Dialog} open title=${row.description} onClose=${onClose} footer=${mayUndo && html`<${Button} danger busy=${act.busy} onClick=${undo}>Take it back<//>`}><${Stack}>
    ${row.isReversed && html`<${Notice} tone="wait">This cost was taken back.<//>`}
    ${canUndo && may.value === false && html`<${Notice}>Somebody else wrote this cost. The bookkeeper, a supervisor or the owner can take it back.<//>`}
    ${owed?.open && html`<${Notice} tone="wait" title="No supplier is named" action=${store.can('create', 'costSupplier') && html`<${Button} onClick=${() => setNaming(true)}>Name the supplier<//>`}>It is owed, but it does not say to whom.<//>`}
    <${Facts} items=${[['Date', showDate(row.date)], ['Kind', COST_KINDS[row.kind]], row.party && ['From or by', row.party], ['Quantity', `${qty(row.qty)} ${row.unit}`], ['Price of one', php(row.rate)], ...(hasVat([row]) ? [['Cost without VAT', php(row.cost)], ['VAT', php(row.inputVat)]] : [['Cost', php(row.cost)]]), ['Paid or owed', php(row.paid)], ['Paid from', PAID_FROM[row.paidFrom]], owed?.to && ['Owed to', `${owed.to.name}, due ${showDate(owed.to.due)}`], row.reference && ['Reference', row.reference]].filter(Boolean)} />
  <//><//>`;
}

/** The costs of one project, or of one day of it. Opening one lets you take it back. */
export function CostList({ store, ctx, run, project, from, to, file, empty }) {
  const read = useLoad(() => costLedger(store, { project, from, to }), [store, project, from, to]);
  const [shown, setShown] = useState(null);
  return html`<${Loading} of=${read}>${({ value }) => html`<${ListTable} file=${file} caption="Costs" columns=${costColumns(value.rows)} rows=${value.rows} sort="-date" onOpen=${setShown} empty=${empty ?? { title: 'No costs yet', body: 'Post materials, labour, equipment and subcontractors as they come.' }} />`}<//>
    ${shown && html`<${CostDialog} ...${{ store, ctx, run }} row=${shown} onClose=${() => setShown(null)} />`}`;
}
