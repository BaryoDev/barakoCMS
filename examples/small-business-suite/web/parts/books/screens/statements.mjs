// The statements that are read from top to bottom: groups of accounts with their totals.
import { html, DataTable, Notice, Panel, Select, SheetRows, SheetTable, Stack, Columns, dec, money, useKept } from '../../../shell/kit.mjs';
import { useChart, useProjectNames } from './common.mjs';
import { activitiesByFund, balanceSheet, incomeStatement } from '../reports.mjs';
import { ReportPage, ListTable } from './report.mjs';

const LOOKS = { group: (text) => html`<strong>${text}</strong>`, total: (text) => html`<strong>${text}</strong>` };

/** Rows of { text, amount, look, code } for one kind of account. */
function rowsOf({ groups, total }, what) {
  const grouped = groups.flatMap((group) => [
    { text: group.name || 'Other', look: 'group' }, ...group.rows.map((row) => ({ text: `${row.code} ${row.name}`, amount: row.amount, code: row.code })),
    ...(groups.length > 1 ? [{ text: `Total, ${(group.name || 'other').toLowerCase()}`, amount: group.total, look: 'total' }] : []),
  ]);
  return [...grouped, { text: `Total ${what}`, amount: total, look: 'total' }];
}

const statementColumns = [
  { key: 'text', title: 'Account', sort: false, wrap: true, render: (row) => LOOKS[row.look]?.(row.text) ?? row.text },
  { key: 'amount', title: 'Amount', type: 'money', sort: false, render: (row) => (row.amount === undefined ? '' : LOOKS[row.look]?.(money(row.amount)) ?? money(row.amount)) },
];

const Statement = ({ title, rows }) => html`<${Panel} title=${title}><${DataTable} caption=${title} columns=${statementColumns} rows=${rows} rowKey=${(row) => rows.indexOf(row)} phone="scroll" /><//>`;
const onPaper = (title, rows) => [[title, undefined, 'strong'], ...rows.map((row) => [row.text, row.amount === undefined ? undefined : money(row.amount), row.look === 'total' ? 'strong' : undefined])];

function useFilters({ store }) {
  const { funds } = useChart(store);
  const projects = [...useProjectNames(store)].map(([value, label]) => ({ value, label }));
  const [project, setProject] = useKept('project', '');
  const [fund, setFund] = useKept('fund', '');
  const pick = (label, all, value, onValue, options) => options.length > 0 && html`<${Select} label=${label} value=${value} onValue=${onValue} options=${[{ value: '', label: all }, ...options]} />`;
  const boxes = (projects.length > 0 || funds.length > 0) && html`<${Columns} min=${220}>${pick('Project', 'The whole business', project, setProject, projects)}${pick('Fund', 'Every fund', fund, setFund, funds)}<//>`;
  return { boxes, chosen: { project: project || undefined, fund: fund || undefined }, deps: [project, fund] };
}

export function IncomeReport({ store, ctx }) {
  const { boxes, chosen, deps } = useFilters({ store });
  const words = (value) => (value.netIncome < 0 ? 'Loss' : 'Income left after expenses');
  return html`<${ReportPage} ...${{ store, ctx, deps }} title="Income statement" sub="What the business earned and spent between two dates." name="income-statement" filters=${boxes}
    load=${(range) => incomeStatement(store, { ...range, ...chosen })}
    figures=${(value) => [{ label: 'Income', type: 'money', value: value.income.total }, { label: 'Expenses', type: 'money', value: value.expenses.total }, { label: words(value), type: 'money', value: value.netIncome, tone: value.netIncome < 0 ? 'bad' : undefined }]}
    paper=${(value) => html`<${SheetRows} rows=${[...onPaper('Income', rowsOf(value.income, 'income')), ...onPaper('Expenses', rowsOf(value.expenses, 'expenses')), [words(value), money(value.netIncome), 'strong']]} />`}>
    ${(value) => html`<${Columns} min=${340}><${Statement} title="Income" rows=${rowsOf(value.income, 'income')} /><${Statement} title="Expenses" rows=${rowsOf(value.expenses, 'expenses')} /><//>`}
  <//>`;
}

const equityRows = (value) => {
  const rows = rowsOf(value.equity, 'equity').slice(0, -1);
  return [...rows, { text: 'Income not yet closed to equity', amount: value.currentEarnings }, { text: 'Total liabilities and equity', amount: value.totalLiabilitiesAndEquity, look: 'total' }];
};

export function BalanceSheetReport({ store, ctx }) {
  return html`<${ReportPage} ...${{ store, ctx }} by="date" title="Balance sheet" sub="What the business has and owes at the end of a day." name="balance-sheet" load=${({ date }) => balanceSheet(store, { to: date })}
    warning=${(value) => !value.balanced && html`<${Notice} tone="bad" title="The two sides are not equal">Tell your bookkeeper before you use this.<//>`}
    figures=${(value) => [{ label: 'Has', type: 'money', value: value.assets.total }, { label: 'Owes', type: 'money', value: value.liabilities.total }, { label: 'Owner\'s share', type: 'money', value: dec(value.totalLiabilitiesAndEquity).sub(dec(value.liabilities.total)) }]}
    paper=${(value) => html`<${SheetRows} rows=${[...onPaper('Assets', rowsOf(value.assets, 'assets')), ...onPaper('Liabilities', rowsOf(value.liabilities, 'liabilities')), ...onPaper('Equity', equityRows(value))]} />`}>
    ${(value) => html`<${Columns} min=${340}><${Statement} title="Assets" rows=${rowsOf(value.assets, 'assets')} />
      <${Stack}><${Statement} title="Liabilities" rows=${rowsOf(value.liabilities, 'liabilities')} /><${Statement} title="Equity" rows=${equityRows(value)} /><//><//>`}
  <//>`;
}

const fundColumns = [
  { key: 'name', title: 'Fund', wrap: true }, { key: 'kind', title: 'Kind' }, { key: 'opening', title: 'At the start', type: 'money', total: true }, { key: 'income', title: 'Received', type: 'money', total: true, value: (fund) => fund.income.total },
  { key: 'expenses', title: 'Spent', type: 'money', total: true, value: (fund) => fund.expenses.total }, { key: 'moved', title: 'Moved', type: 'money', total: true }, { key: 'closing', title: 'At the end', type: 'money', total: true },
];
const fundDetail = (fund) => [...rowsOf(fund.income, 'received'), ...rowsOf(fund.expenses, 'spent')].filter((row) => row.look !== 'group');

export function FundsReport({ store, ctx }) {
  return html`<${ReportPage} ...${{ store, ctx }} title="Fund activities" sub="For a non-profit: what each fund began with, received, spent and still holds." name="fund-activities" load=${(range) => activitiesByFund(store, range)}
    paper=${(value) => html`<${SheetTable} columns=${fundColumns} rows=${value.funds} />${value.funds.map((fund) => html`<${SheetRows} key=${fund.code} rows=${onPaper(fund.name, fundDetail(fund))} />`)}`}>
    ${(value, { file }) => html`<${Stack}>
      <${ListTable} file=${file} caption="Funds" columns=${fundColumns} rows=${value.funds} rowKey=${(fund) => fund.code} capped=${value.capped} empty=${{ title: 'No fund had money on these days', body: 'Add funds under Accounts, then name the fund on a voucher or an entry.' }} />
      ${value.funds.map((fund) => html`<${Statement} key=${fund.code} title=${fund.name} rows=${fundDetail(fund)} />`)}
    <//>`}
  <//>`;
}
