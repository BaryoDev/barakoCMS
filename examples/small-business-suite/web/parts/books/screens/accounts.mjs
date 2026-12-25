import { html, Screen, Button, Checkbox, Choice, Dialog, Empty, Form, Loading, Select, Stack, StatusTag, Tabs, TextInput, useAction, useForm, useLoad, useKept, useState, useToast } from '../../../shell/kit.mjs';
import { ACCOUNTS, CODES } from '../chart.mjs';
import { addAccount, addFund, setUpChart } from '../commands.mjs';
import { useBalances } from './common.mjs';
import { ListTable } from './report.mjs';

const KINDS = [
  { value: 'Asset', label: 'Asset', note: 'what the business has' }, { value: 'Liability', label: 'Liability', note: 'what it owes' }, { value: 'Equity', label: 'Equity', note: 'the owner\'s share' },
  { value: 'Income', label: 'Income', note: 'what it earns' }, { value: 'Expense', label: 'Expense', note: 'what it spends' },
];
const FUND_KINDS = [{ value: 'Restricted', label: 'Restricted', note: 'the giver said what for' }, { value: 'Unrestricted', label: 'Unrestricted', note: 'for any use' }];
const GROUPS = [...new Set(ACCOUNTS.map((account) => account.Group))];
const FIXED = new Set(Object.values(CODES));

const inUse = { key: 'Inactive', title: 'In use', value: (row) => (row.Inactive ? 'No' : 'Yes'), render: (row) => (row.Inactive ? html`<${StatusTag}>Not in use<//>` : 'Yes') };
const accountColumns = (balances) => [
  { key: 'Code', title: 'Number' }, { key: 'Name', title: 'Account', wrap: true }, { key: 'Kind', title: 'Kind' }, { key: 'Group', title: 'Group' },
  { key: 'balance', title: 'Balance now', type: 'money', value: (row) => { const held = balances?.get(row.Code); return !held ? null : row.Normal === 'Credit' ? held.neg() : held; } }, inUse,
];
const fundColumns = [{ key: 'Code', title: 'Code' }, { key: 'Name', title: 'Fund', wrap: true }, { key: 'Kind', title: 'Kind' }, { key: 'Giver', title: 'Given by' }, { key: 'Purpose', title: 'For', wrap: true }, inUse];

function useEntries(store, type) {
  const read = useLoad(async () => (await store.list(type)).map((entry) => ({ ...entry.data, id: entry.id, entry })), [store, type]);
  return { ...read, rows: read.value ?? [] };
}

/** A name or a switch on an account or a fund is changed in place; its number and kind stay, because entries were made with them. */
async function change(store, { entry }, patch) {
  await store.update(entry.id, { ...entry.data, ...patch }, { version: entry.version });
}

function AccountDialog({ store, run, row, onClose }) {
  const toast = useToast();
  const form = useForm({
    initial: { code: row?.Code ?? '', name: row?.Name ?? '', kind: row?.Kind ?? 'Expense', group: row?.Group ?? 'Operating expenses', used: !row?.Inactive },
    submit: async ({ used, ...values }) => {
      if (row) { await change(store, row, { Name: values.name.trim(), Group: values.group, Inactive: !used }); toast.good(`Account ${row.Code} is saved`); }
      else await run(addAccount, values, { saved: `Account ${values.code.trim()} ${values.name.trim()} is added` });
      onClose();
    },
  });
  const groups = GROUPS.includes(form.values.group) || !form.values.group ? GROUPS : [form.values.group, ...GROUPS];
  return html`<${Dialog} open title=${row ? `Account ${row.Code}` : 'Add an account'} onClose=${onClose}><${Form} form=${form} submitLabel=${row ? 'Save' : 'Add the account'} onCancel=${onClose}>
    <${TextInput} label="Number" required disabled=${Boolean(row)} hint=${row ? 'The number stays, because entries were made with it.' : 'Use a number near accounts of the same kind.'} ...${form.field('code')} />
    <${TextInput} label="Name" required ...${form.field('name')} />
    ${!row && html`<${Choice} label="Kind" required options=${KINDS} ...${form.field('kind')} />`}
    <${Select} label="Group in the reports" options=${groups} ...${form.field('group')} />
    ${row && (FIXED.has(row.Code) ? html`<p class="hint">The suite posts to this account by itself, so it stays in use.</p>` : html`<${Checkbox} label="In use" ...${form.field('used')} />`)}
  <//><//>`;
}

function FundDialog({ store, run, row, onClose }) {
  const toast = useToast();
  const form = useForm({
    initial: { code: row?.Code ?? '', name: row?.Name ?? '', kind: row?.Kind ?? '', giver: row?.Giver ?? '', purpose: row?.Purpose ?? '', used: !row?.Inactive },
    submit: async ({ used, ...values }) => {
      if (row) { await change(store, row, { Name: values.name.trim(), Giver: values.giver, Purpose: values.purpose, Inactive: !used }); toast.good(`Fund ${row.Code} is saved`); }
      else await run(addFund, values, { saved: `Fund ${values.name.trim()} is added` });
      onClose();
    },
  });
  return html`<${Dialog} open title=${row ? `Fund ${row.Code}` : 'Add a fund'} onClose=${onClose}><${Form} form=${form} submitLabel=${row ? 'Save' : 'Add the fund'} onCancel=${onClose}>
    <${TextInput} label="Short code" required disabled=${Boolean(row)} ...${form.field('code')} />
    <${TextInput} label="Name" required ...${form.field('name')} />
    ${!row && html`<${Choice} label="Kind" required options=${FUND_KINDS} ...${form.field('kind')} />`}
    <${TextInput} label="Given by" ...${form.field('giver')} />
    <${TextInput} label="What it is for" multiline ...${form.field('purpose')} />
    ${row && html`<${Checkbox} label="In use" ...${form.field('used')} />`}
  <//><//>`;
}

function Accounts({ store, run, rows, navigate, may, onOpen }) {
  const balances = useBalances(store);
  const act = useAction();
  const setUp = () => act.go(() => run(setUpChart, {}, { saved: ({ result }) => ({ title: `${result.added} accounts added`, detail: 'Now write the opening balances: what the business has and owes today.', openLabel: 'Opening balances', open: () => navigate('books-opening') }) }));
  if (rows.length === 0) return html`<${Empty} title="There are no accounts yet" body="The starter list fits a hotel, a shop, a contractor and a non-profit. You can add your own later." action=${may && html`<${Button} main busy=${act.busy} onClick=${setUp}>Set up the starter list<//>`} />`;
  return html`<${ListTable} file="accounts" caption="Accounts" columns=${accountColumns(balances)} rows=${rows} sort="Code" onOpen=${may ? onOpen : undefined} openLabel="Change" />`;
}

/** The list of accounts, and the funds of a business that keeps gifts apart. */
export function AccountsScreen({ store, run, navigate }) {
  const [tab, setTab] = useKept('tab', 'accounts');
  const [editing, setEditing] = useState(null);
  const accounts = useEntries(store, 'account');
  const funds = useEntries(store, 'fund');
  const isFunds = tab === 'funds';
  const may = store.can('create', isFunds ? 'fund' : 'account');
  const hasAdd = may && (isFunds || accounts.rows.length > 0);
  const Editor = isFunds ? FundDialog : AccountDialog;
  return html`<${Screen} title="Accounts" sub="Where each amount in the books belongs."
    main=${hasAdd && html`<${Button} main icon="plus" onClick=${() => setEditing({})}>${isFunds ? 'Add a fund' : 'Add an account'}<//>`}
    more=${accounts.rows.length > 0 && html`<${Button} onClick=${() => navigate('books-opening')}>Opening balances<//>`}>
    <${Tabs} label="Accounts and funds" value=${tab} onValue=${setTab} tabs=${[{ id: 'accounts', title: 'Accounts', count: accounts.rows.length }, { id: 'funds', title: 'Funds', count: funds.rows.length }]}>
      <${Loading} of=${isFunds ? funds : accounts}>${() => (isFunds
        ? html`<${Stack}><${ListTable} file="funds" caption="Funds" columns=${fundColumns} rows=${funds.rows} sort="Code" onOpen=${may ? (row) => setEditing({ row }) : undefined} openLabel="Change"
            empty=${{ title: 'No funds', body: 'A non-profit keeps a fund for each gift with a purpose. Other businesses need none.' }} /><//>`
        : html`<${Accounts} ...${{ store, run, navigate, may }} rows=${accounts.rows} onOpen=${(row) => setEditing({ row })} />`)}<//>
    <//>
    ${editing && html`<${Editor} ...${{ store, run }} row=${editing.row} onClose=${() => setEditing(null)} />`}
  <//>`;
}
