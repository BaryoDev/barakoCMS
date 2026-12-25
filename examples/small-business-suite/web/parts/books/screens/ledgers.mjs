// The reports that list entries: trial balance, ledger, cash book, general journal and the VAT figures.
import { html, Columns, DataTable, Empty, Notice, Panel, SearchPicker, Select, SheetRows, SheetTable, Stack, money, useKept, useState } from '../../../shell/kit.mjs';
import { CODES } from '../chart.mjs';
import { cashBook, journalList, ledger, trialBalance, vatSummary } from '../reports.mjs';
import { ORIGINS, originOptions, useChart, useProjectNames } from './common.mjs';
import { ListTable, ReportPage } from './report.mjs';
import { EntryDialog } from './journal.mjs';

const some = (value) => value || null;
const NOT_EQUAL = html`<${Notice} tone="bad" title="Debits and credits are not equal">Tell your bookkeeper before you use this.<//>`;

const trialColumns = [
  { key: 'account', title: 'Account', value: (row) => `${row.code} ${row.name}`, wrap: true }, { key: 'opening', title: 'Before', type: 'money', value: (row) => some(row.opening) },
  { key: 'debits', title: 'Debits', type: 'money', total: true, value: (row) => some(row.debits) }, { key: 'credits', title: 'Credits', type: 'money', total: true, value: (row) => some(row.credits) },
  { key: 'debit', title: 'Debit balance', type: 'money', total: true, value: (row) => some(row.debit) }, { key: 'credit', title: 'Credit balance', type: 'money', total: true, value: (row) => some(row.credit) },
];

export function TrialBalanceReport({ store, ctx, navigate }) {
  return html`<${ReportPage} ...${{ store, ctx }} title="Trial balance" sub="Every account with what moved and what it holds. Open one to see its entries." name="trial-balance" load=${(range) => trialBalance(store, range)}
    warning=${(value) => !value.balanced && NOT_EQUAL} figures=${(value) => [{ label: 'Debit balances', type: 'money', value: value.totals.debit }, { label: 'Credit balances', type: 'money', value: value.totals.credit, tone: value.balanced ? 'good' : 'bad', note: value.balanced ? 'Equal' : 'Not equal' }]}
    columns=${() => trialColumns} rowKey=${(row) => row.code} phone="cards" onOpen=${(row) => navigate('reports-ledger', { id: row.code })} openLabel="See the entries of" />`;
}

const ledgerColumns = (projects) => [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Entry' }, { key: 'description', title: 'Description', wrap: true },
  { key: 'note', title: 'Note', wrap: true, value: (row) => [row.memo, row.party, projects.get(row.project), row.fund && `Fund ${row.fund}`].filter(Boolean).join(', ') },
  { key: 'debit', title: 'Debit', type: 'money', total: true, value: (row) => some(row.debit) }, { key: 'credit', title: 'Credit', type: 'money', total: true, value: (row) => some(row.credit) }, { key: 'balance', title: 'Balance', type: 'money', sort: false },
];

export function LedgerReport({ store, ctx, run, params }) {
  const [account, setAccount] = useKept('account', params.id ?? CODES.bank);
  const [shown, setShown] = useState('');
  const { options, nameOf } = useChart(store);
  const projects = useProjectNames(store);
  return html`<${ReportPage} ...${{ store, ctx }} deps=${[account]} title="Ledger" sub="One account, entry by entry, with its balance after each." name="ledger" load=${(range) => ledger(store, { account, ...range })}
    filters=${html`<div style=${{ maxWidth: '480px' }}><${SearchPicker} label="Account" value=${account} onValue=${(code) => code && setAccount(code)} options=${options} /></div>`}
    figures=${(value) => [{ label: 'Balance before', type: 'money', value: value.opening }, { label: 'Balance at the end', type: 'money', value: value.closing, note: nameOf(account) }]}
    columns=${() => ledgerColumns(projects)} rowKey=${(row) => `${row.id}${row.balance}${row.memo}`} onOpen=${(row) => setShown(row.id)} phone="cards" />
    ${shown && html`<${EntryDialog} ...${{ store, ctx, run }} id=${shown} onClose=${() => setShown('')} />`}`;
}

const cashColumns = [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Entry' }, { key: 'description', title: 'Description', wrap: true },
  { key: 'in', title: 'In', type: 'money', total: true, value: (row) => some(row.in) }, { key: 'out', title: 'Out', type: 'money', total: true, value: (row) => some(row.out) }, { key: 'balance', title: 'Balance', type: 'money', sort: false },
];

export function CashBookReport({ store, ctx, run }) {
  const { cash } = useChart(store);
  const [account, setAccount] = useKept('account', '');
  const [shown, setShown] = useState('');
  const text = (book) => `${book.code} ${book.name}`;
  return html`<${ReportPage} ...${{ store, ctx }} deps=${[account]} title="Cash book" sub="Money in and out of the cash drawer, the bank and the rest, day by day." name="cash-book" load=${(range) => cashBook(store, { ...range, account: account || undefined })}
    filters=${html`<div style=${{ maxWidth: '360px' }}><${Select} label="Show" value=${account} onValue=${setAccount} options=${[{ value: '', label: 'Cash, bank and the rest' }, ...cash]} /></div>`}
    figures=${({ totals }) => [{ label: 'At the start', type: 'money', value: totals.opening }, { label: 'In', type: 'money', value: totals.in }, { label: 'Out', type: 'money', value: totals.out }, { label: 'At the end', type: 'money', value: totals.closing }]}
    paper=${(value) => value.books.map((book) => html`<${Stack} key=${book.code}><${SheetRows} rows=${[[text(book), undefined, 'strong'], ['At the start', money(book.opening)]]} /><${SheetTable} columns=${cashColumns} rows=${book.rows} /><${SheetRows} rows=${[['At the end', money(book.closing), 'strong']]} /><//>`)}>
    ${(value, { file }) => (value.books.length === 0 ? html`<${Empty} title="No money moved on these days" />` : value.books.map((book) => html`<${Panel} key=${book.code} title=${text(book)}><${Stack}>
      <p>Began with ${money(book.opening)} and ended with <strong>${money(book.closing, { currency: true })}</strong>.</p>
      <${ListTable} file=${`${file}-${book.code}`} caption=${text(book)} columns=${cashColumns} rows=${book.rows} rowKey=${(row) => book.rows.indexOf(row)} capped=${value.capped} onOpen=${(row) => setShown(row.id)} empty=${{ title: 'Nothing moved here on these days' }} />
    <//><//>`))}
  <//>
  ${shown && html`<${EntryDialog} ...${{ store, ctx, run }} id=${shown} onClose=${() => setShown('')} />`}`;
}

const journalColumns = [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Entry' }, { key: 'description', title: 'Description', wrap: true }, { key: 'account', title: 'Account', wrap: true },
  { key: 'debit', title: 'Debit', type: 'money', total: true }, { key: 'credit', title: 'Credit', type: 'money', total: true },
];
const flatLines = ({ rows }) => rows.flatMap((entry) => entry.lines.map((line, index) => ({
  key: `${entry.id}-${index}`, id: entry.id, date: entry.date, number: entry.number, description: entry.description, account: `${line.Account} ${line.name}`, debit: some(line.Debit), credit: some(line.Credit),
})));

export function JournalReport({ store, ctx, run }) {
  const [origin, setOrigin] = useKept('origin', '');
  const [shown, setShown] = useState('');
  return html`<${ReportPage} ...${{ store, ctx }} deps=${[origin]} title="Journal, line by line" sub="Every debit and credit in the order they were posted." name="journal" load=${(range) => journalList(store, { ...range, origin: origin || undefined })}
    filters=${html`<div style=${{ maxWidth: '280px' }}><${Select} label="Posted from" value=${origin} onValue=${setOrigin} options=${originOptions} /></div>`}
    columns=${() => journalColumns} rows=${flatLines} rowKey=${(row) => row.key} onOpen=${(row) => setShown(row.id)} />
    ${shown && html`<${EntryDialog} ...${{ store, ctx, run }} id=${shown} onClose=${() => setShown('')} />`}`;
}

const NOT_A_FILING = html`<${Notice} tone="wait" title="For your bookkeeper. Not a tax filing.">These are the VAT amounts in the books. Your bookkeeper checks them before anything is filed.<//>`;
const VAT_NOTICES = {
  Yes: NOT_A_FILING,
  Part: html`${NOT_A_FILING}<${Notice} title="Registered for VAT on some of these days only">VAT belongs only to the days on which the business is registered. Choose other dates to see them apart.<//>`,
  No: html`<${Notice} title="Not registered for VAT on these days">The business charges no VAT and claims none. VAT on a supplier's bill is part of the cost.<//>`,
  Leftover: html`<${Notice} tone="wait" title="There is VAT here, but the business was not registered on these days">It can come from an earlier entry that was taken back. Ask your bookkeeper to look at it before anything is filed.<//>`,
};
const noticeOf = ({ registered, output, input }) => VAT_NOTICES[registered === 'No' && output.length + input.length > 0 ? 'Leftover' : registered];
const isWithoutVat = ({ registered, output, input }) => registered === 'No' && output.length + input.length === 0;
const incomeLabel = (value) => (isWithoutVat(value) ? 'Income' : 'Income without VAT');
const vatColumns = [{ key: 'origin', title: 'Posted from', value: (row) => ORIGINS[row.origin] ?? row.origin }, { key: 'amount', title: 'VAT', type: 'money', total: true }];

export function VatReport({ store, ctx }) {
  const words = (value) => (value.difference < 0 ? 'More VAT paid than charged' : 'VAT charged less VAT paid');
  const none = { title: 'No VAT here on these days' };
  return html`<${ReportPage} ...${{ store, ctx }} title="VAT summary" sub="What the books say about VAT, for your bookkeeper." name="vat-summary" load=${(range) => vatSummary(store, range)} warning=${noticeOf}
    figures=${(value) => [...(isWithoutVat(value) ? [] : [{ label: 'VAT charged to customers', type: 'money', value: value.outputVat }, { label: 'VAT paid to suppliers', type: 'money', value: value.inputVat }, { label: words(value), type: 'money', value: value.difference }]), { label: incomeLabel(value), type: 'money', value: value.income }]}
    paper=${(value) => (isWithoutVat(value) ? html`<${SheetRows} rows=${[[incomeLabel(value), money(value.income)]]} />` : html`<${SheetRows} rows=${[['VAT charged to customers', money(value.outputVat)], ['VAT paid to suppliers', money(value.inputVat)], [words(value), money(value.difference), 'strong'], ['Income without VAT', money(value.income)]]} />
      <h3>Charged to customers</h3><${SheetTable} columns=${vatColumns} rows=${value.output} /><h3>Paid to suppliers</h3><${SheetTable} columns=${vatColumns} rows=${value.input} />`)}>
    ${(value) => !isWithoutVat(value) && html`<${Columns} min=${320}>
      <${Panel} title="Charged to customers"><${DataTable} caption="VAT charged" columns=${vatColumns} rows=${value.output} rowKey=${(row) => row.origin} empty=${none} /><//>
      <${Panel} title="Paid to suppliers"><${DataTable} caption="VAT paid" columns=${vatColumns} rows=${value.input} rowKey=${(row) => row.origin} empty=${none} /><//>
    <//>`}
  <//>`;
}
