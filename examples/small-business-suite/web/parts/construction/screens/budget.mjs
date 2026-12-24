import { html, DataTable, Dialog, KeyFigure, KeyFigures, Notice, Stack, useState, money } from '../../../shell/kit.mjs';
import { Bar, COST_KINDS, ListTable, Steps } from './common.mjs';

export const budgetColumns = [
  { key: 'description', title: 'Work item', value: (row) => [row.itemNo, row.description].filter(Boolean).join(' '), wrap: true },
  { key: 'budget', title: 'Budget', type: 'money', total: true, value: (row) => row.budget.total }, { key: 'actual', title: 'Spent', type: 'money', total: true, value: (row) => row.actual.total },
  { key: 'percent', title: 'Billed %', type: 'number' }, { key: 'variance', title: 'Better or worse', type: 'money', total: true, render: (row) => html`<span style=${row.variance < 0 ? { color: 'var(--bad)', fontWeight: 650 } : {}}>${money(row.variance)}</span>` },
  { key: 'bar', title: 'Spent of budget', sort: false, value: () => '', render: (row) => html`<${Bar} part=${row.actual.total} whole=${row.budget.total} words="spent" />` },
];
export const onPaper = budgetColumns.filter((column) => column.key !== 'bar');

/** The rows with, last, the costs that name no work item, so that the total is the whole cost. */
export const budgetRows = ({ rows, unassigned }) => (unassigned.total === 0 ? rows : [...rows, {
  id: 'none', itemNo: '', description: 'Costs without a work item', budget: { total: 0 }, actual: unassigned, percent: null, earned: 0, variance: -unassigned.total, left: -unassigned.total,
}]);

export const budgetFigures = ({ totals }) => [
  { label: 'Budget', type: 'money', value: totals.budget }, { label: 'Spent so far', type: 'money', value: totals.actual },
  { label: totals.variance < 0 ? 'Spent more than planned' : 'Spent less than planned', type: 'money', value: Math.abs(totals.variance), note: `The work billed so far had a budget of ${money(totals.earned)}`, tone: totals.variance < 0 ? 'bad' : 'good' },
  { label: 'Budget left', type: 'money', value: totals.left },
];

function KindDialog({ row, onClose }) {
  const kinds = Object.entries(COST_KINDS).filter(([kind]) => row.budget[kind] || row.actual[kind]);
  return html`<${Dialog} open title=${row.description} onClose=${onClose}><${Stack}>
    <${DataTable} caption="By kind of cost" columns=${[{ key: 'kind', title: 'Kind' }, { key: 'budget', title: 'Budget', type: 'money', total: true }, { key: 'actual', title: 'Spent', type: 'money', total: true }]} rows=${kinds.map(([kind, title]) => ({ id: kind, kind: title, budget: row.budget[kind] ?? 0, actual: row.actual[kind] ?? 0 }))} empty=${{ title: 'Nothing planned or spent yet' }} />
    <${Steps} label="What it means" rows=${[{ label: 'Budget for the work billed so far', note: `${row.percent ?? 0}% of the budget`, value: row.earned }, { label: 'Spent so far', value: row.actual.total }, { label: row.variance < 0 ? 'Spent more than planned' : 'Spent less than planned', value: Math.abs(row.variance), strong: true }]} />
  <//><//>`;
}

/** Budget against actual by work item, both without the VAT that can be claimed. */
export function BudgetTable({ value, file = 'budget-and-cost', figures = true }) {
  const [shown, setShown] = useState(null);
  const rows = budgetRows(value);
  return html`<${Stack}>
    ${figures && html`<${KeyFigures} label="Budget and cost">${budgetFigures(value).map((figure) => html`<${KeyFigure} key=${figure.label} ...${figure} />`)}<//>`}
    <p class="hint">${value.hasVat && 'Without VAT. '}"Better or worse" is the budget for the work billed so far less what was spent. Below zero means the work cost more than planned.</p>
    ${value.unassigned.total !== 0 && html`<${Notice} tone="wait">Some costs name no work item. They are on the last line.<//>`}
    <${ListTable} file=${file} caption="Budget against actual cost" columns=${budgetColumns} rows=${rows} capped=${value.capped} onOpen=${setShown} empty=${{ title: 'No budget yet', body: 'The budget comes from the quotation the client accepts.' }} />
    ${shown && html`<${KindDialog} row=${shown} onClose=${() => setShown(null)} />`}
  <//>`;
}
