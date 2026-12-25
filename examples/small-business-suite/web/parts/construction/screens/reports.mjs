import { html, Columns, SearchPicker, Select, SheetRows, SheetTable, money, sum, useKept, useState } from '../../../shell/kit.mjs';
import { budgetVsActual, costLedger, labourSummary, projectList, receivables } from '../reports.mjs';
import { BudgetTable, budgetFigures, budgetRows, onPaper } from './budget.mjs';
import { CostDialog, costColumns } from './cost-list.mjs';
import { COST_KINDS, ReportPage, optionsOf, useProjects } from './common.mjs';
import { projectColumns } from './projects.mjs';

const paperProjects = projectColumns.map((column) => (column.key === 'spent' ? { key: 'cost', title: 'Cost', type: 'money', total: true } : { ...column, render: undefined }));

export function ProjectsReport({ store, ctx, navigate }) {
  return html`<${ReportPage} ...${{ store, ctx }} by="now" title="All projects" sub="Where every project stands now." name="project-list" load=${async () => projectList(store)} columns=${() => projectColumns} onOpen=${(row) => navigate('construction-project', { id: row.id })}
    paper=${(value) => html`<${SheetTable} columns=${paperProjects} rows=${value.rows} />`} />`;
}

const budgetPaper = (value) => html`<${SheetRows} rows=${budgetFigures(value).map(({ label, value: figure, note }) => [note ? `${label} (${note})` : label, money(figure)])} />
  <${SheetTable} columns=${onPaper} rows=${budgetRows(value)} /><p>${value.hasVat && 'Without VAT. '}Better or worse is the budget for the work billed so far less what was spent.</p>`;

export function BudgetReport({ store, ctx }) {
  const projects = useProjects(store, ['Ongoing', 'Completed', 'Closed']);
  const [picked, setPicked] = useState('');
  const project = picked || projects.rows.find((row) => row.state === 'Ongoing')?.id || projects.rows[0]?.id || '';
  const title = projects.rows.find((row) => row.id === project)?.title;
  const none = { rows: [], totals: { budget: 0, actual: 0, earned: 0, variance: 0, left: 0 }, unassigned: { total: 0 } };
  return html`<${ReportPage} ...${{ store, ctx }} by="date" deps=${[project]} title="Budget against actual cost" sub=${title ?? 'One project at a time.'} name="project-budget" load=${({ date }) => (project ? budgetVsActual(store, { project, to: date }) : none)}
    filters=${html`<div style=${{ maxWidth: '480px' }}><${SearchPicker} label="Project" value=${project} onValue=${setPicked} options=${projects.rows} /></div>`} figures=${budgetFigures}
    paper=${(value) => html`${title && html`<${SheetRows} rows=${[['Project', title]]} />`}${budgetPaper(value)}`}>
    ${(value, { file }) => html`<${BudgetTable} value=${value} file=${file} figures=${false} />`}
  <//>`;
}

const owedColumns = [
  { key: 'name', title: 'Project', wrap: true }, { key: 'client', title: 'Client', wrap: true }, { key: 'since', title: 'Oldest unpaid billing', type: 'date' }, { key: 'days', title: 'Days', type: 'number', value: (row) => (row.since ? row.days : null) },
  { key: 'owed', title: 'Owed', type: 'money', total: true }, { key: 'retentionHeld', title: 'Retention held', type: 'money', total: true },
];
const olderThan = (rows, days) => sum(rows.filter((row) => row.days > days).map((row) => row.owed));

export function ReceivablesReport({ store, ctx, navigate }) {
  return html`<${ReportPage} ...${{ store, ctx }} by="date" title="Owed by clients" sub="What is billed and not paid, with the age of the oldest billing. Retention is shown apart: it is not due yet." name="project-receivables" load=${({ date }) => receivables(store, { date })}
    figures=${({ rows, totals }) => [{ label: 'Owed in all', type: 'money', value: totals.owed }, { label: 'Waiting more than 30 days', type: 'money', value: olderThan(rows, 30) }, { label: 'Retention held', type: 'money', value: totals.retentionHeld }]}
    columns=${() => owedColumns} onOpen=${(row) => navigate('construction-project', { id: row.project, tab: 'billings' })} rowKey=${(row) => row.project} empty=${{ title: 'No client owes anything' }} />`;
}

export function CostsReport({ store, ctx, run }) {
  const projects = useProjects(store);
  const [project, setProject] = useKept('project', '');
  const [kind, setKind] = useKept('kind', '');
  const [shown, setShown] = useState(null);
  const names = new Map(projects.rows.map((row) => [row.id, row.title]));
  const withProject = ([what, ...others]) => [{ ...what, value: (row) => [row.description, names.get(row.project)].filter(Boolean).join(', '), render: (row) => html`${what.render(row)}<br /><span class="hint">${names.get(row.project)}</span>` }, ...others];
  return html`<${ReportPage} ...${{ store, ctx }} deps=${[project, kind]} title="Project costs" sub="Every cost posted to a project." name="project-costs" load=${(range) => costLedger(store, { ...range, project: project || undefined, kind: kind || undefined })}
    filters=${html`<${Columns} min=${220}><${Select} label="Project" value=${project} onValue=${setProject} options=${[{ value: '', label: 'Every project' }, ...projects.rows.map((row) => ({ value: row.id, label: row.title }))]} /><${Select} label="Kind of cost" value=${kind} onValue=${setKind} options=${[{ value: '', label: 'Every kind' }, ...optionsOf(COST_KINDS)]} /><//>`}
    columns=${({ rows }) => (project ? costColumns(rows) : withProject(costColumns(rows)))} sort="-date" onOpen=${setShown} empty=${{ title: 'No costs on these days' }} />
    ${shown && html`<${CostDialog} ...${{ store, ctx, run }} row=${shown} onClose=${() => setShown(null)} />`}`;
}

const labourColumns = [
  { key: 'name', title: 'Worker' }, { key: 'days', title: 'Days', type: 'qty', total: true }, { key: 'overtime', title: 'Overtime days', type: 'qty', total: true }, { key: 'wages', title: 'Pay', type: 'money', total: true },
];

export function LabourReport({ store, ctx }) {
  const projects = useProjects(store);
  const [project, setProject] = useKept('project', '');
  return html`<${ReportPage} ...${{ store, ctx }} title="Labour by worker" sub="Days worked and pay, for the payroll." name="project-labour" deps=${[project]} load=${(range) => labourSummary(store, { ...range, project: project || undefined })}
    filters=${html`<div style=${{ maxWidth: '360px' }}><${Select} label="Project" value=${project} onValue=${setProject} options=${[{ value: '', label: 'Every project' }, ...projects.rows.map((row) => ({ value: row.id, label: row.title }))]} /></div>`}
    columns=${() => labourColumns} rowKey=${(row) => row.worker || row.name} empty=${{ title: 'No labour on these days' }} />`;
}
