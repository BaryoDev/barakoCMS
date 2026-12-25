import { html, Button, Dialog, DataTable, Facts, Notice, Loading, Select, SheetRows, SheetTable, Stack, StatusTag, useAction, useConfirm, useLoad, useKept, useState, isDay, showDate, monthStart, addDays } from '../../../shell/kit.mjs';
import { reverseEntry } from '../commands.mjs';
import { hasWrongDate } from '../commands/common.mjs';
import { journalList } from '../reports.mjs';
import { ORIGINS, dateText, originOptions, plural, useProjectNames, useShown } from './common.mjs';
import { Paper as PrintSheet, ReportPage, Signatures } from './report.mjs';
import { daysLeft } from './posting.mjs';

const REVERSIBLE = ['Manual', 'Opening', 'Closing'];

const lineColumns = (projects) => [
  { key: 'account', title: 'Account', value: (line) => `${line.Account} ${line.name}`, wrap: true },
  { key: 'Debit', title: 'Debit', type: 'money', value: (line) => line.Debit || null, total: true },
  { key: 'Credit', title: 'Credit', type: 'money', value: (line) => line.Credit || null, total: true },
  { key: 'note', title: 'Note', value: (line) => [line.Memo, line.Party, projects.get(line.Project), line.Fund && `Fund ${line.Fund}`].filter(Boolean).join(', '), wrap: true },
];

export function EntryPaper({ store, ctx, entry, columns, onClose }) {
  return html`<${PrintSheet} name="journal-entry" ...${{ store, ctx, onClose }} title="Journal entry" number=${entry.number}>
    <${SheetRows} rows=${[['Date', dateText(entry.date)], ['For', entry.description], ['Posted from', ORIGINS[entry.origin] ?? entry.origin]]} />
    <${SheetTable} columns=${columns} rows=${entry.lines} />
    <${Signatures} names=${['Prepared by', 'Checked by']} />
  <//>`;
}

/** One entry with its lines: print it, or post its opposite. */
export function EntryDialog({ store, ctx, run, id, onClose }) {
  const read = useLoad(async () => (await journalList(store)).rows.find((row) => row.id === id) ?? null, [store, id]);
  const projects = useProjectNames(store);
  const ask = useConfirm();
  const act = useAction();
  const [printing, setPrinting] = useState(false);
  const entry = read.value;
  const columns = lineColumns(projects);
  const mayReverse = entry && (REVERSIBLE.includes(entry.origin) || !isDay(entry.date)) && !entry.reverses && !entry.reversedBy && store.can('create', 'journal');
  const reverse = async () => {
    const day = hasWrongDate(ctx, entry.date) ? 'gets the same date, so the two cancel each other in every report' : 'is posted today';
    const yes = await ask({ title: `Reverse ${entry.number}?`, body: `An entry with the opposite amounts ${day}. Both stay in the journal.`, confirmLabel: 'Post the reversal', danger: true, reason: 'Why is it reversed?' });
    if (yes) await act.go(() => run(reverseEntry, { entry: entry.id, reason: yes.reason }, { saved: { title: `${entry.number} is reversed`, detail: 'Write the right entry now if one is needed.' } }));
  };
  const footer = entry && html`${mayReverse && html`<${Button} danger busy=${act.busy} onClick=${reverse}>Reverse it<//>`}<${Button} main icon="print" onClick=${() => setPrinting(true)}>Print<//>`;
  if (printing) return html`<${EntryPaper} ...${{ store, ctx, entry, columns }} onClose=${() => setPrinting(false)} />`;
  return html`<${Dialog} open title=${entry ? `Entry ${entry.number}` : 'Entry'} size="large" onClose=${onClose} footer=${footer}>
    <${Loading} of=${read}>${() => (entry ? html`<${Stack}>
      ${!isDay(entry.date) && !entry.reversedBy && !entry.reverses && html`<${Notice} tone="bad" title="This date is not a day of the calendar">Reverse the entry, then write it again with the right date. Until then the month cannot be closed.<//>`}
      ${entry.reversedBy && html`<${Notice} tone="wait">This entry was reversed. A later entry cancels it.<//>`}
      <${Facts} items=${[['Date', dateText(entry.date)], ['Posted from', ORIGINS[entry.origin] ?? entry.origin], ['For', entry.description], entry.by && ['Written by', entry.by]].filter(Boolean)} />
      <${DataTable} caption="Lines" columns=${columns} rows=${entry.lines} rowKey=${(line) => entry.lines.indexOf(line)} phone="cards" />
    <//>` : html`<${Notice} tone="wait">This entry is no longer there.<//>`)}<//>
  <//>`;
}

const columns = [
  { key: 'number', title: 'Number' }, { key: 'date', title: 'Date', type: 'date', render: (row) => dateText(row.date) }, { key: 'origin', title: 'Posted from', value: (row) => ORIGINS[row.origin] ?? row.origin },
  { key: 'description', title: 'Description', wrap: true, render: (row) => html`${row.description}${row.reversedBy && html` <${StatusTag}>Reversed<//>`}` },
  { key: 'total', title: 'Amount', type: 'money', total: true },
];

/** Says so when the last days are not in the books yet, because every figure here is short of them. */
function NotPosted({ store, ctx, navigate }) {
  const { value } = useLoad(() => daysLeft(store, { from: monthStart(addDays(monthStart(ctx.businessDate), -1)), to: ctx.businessDate }, ctx), [store, ctx.businessDate]);
  if (!value?.length) return null;
  return html`<${Notice} tone="wait" title=${`${plural(value.length, 'day')} not in the books yet`} action=${html`<${Button} onClick=${() => navigate('books-post')}>Go to Post the day<//>`}>From ${showDate(value[0].date)}. The figures here do not hold them.<//>`;
}

export function JournalScreen({ store, ctx, run, navigate, params }) {
  const [origin, setOrigin] = useKept('origin', '');
  const [shown, setShown] = useShown(params, () => navigate('books-journal'));
  return html`<${ReportPage} ...${{ store, ctx }} title="Journal" sub="Every entry in the books. Nothing is changed or removed here: a mistake is reversed." name="journal-list"
    main=${html`<${Button} main icon="plus" onClick=${() => navigate('books-entry')}>Write an entry<//>`}
    load=${(range) => journalList(store, { ...range, origin: origin || undefined })} deps=${[origin]}
    filters=${html`<div style=${{ maxWidth: '280px' }}><${Select} label="Posted from" value=${origin} onValue=${setOrigin} options=${originOptions} /></div><${NotPosted} ...${{ store, ctx, navigate }} />`}
    columns=${() => columns} sort="-number" onOpen=${(row) => setShown(row.id)}
    empty=${{ title: 'No entries on these days', body: 'Choose other days, or post the day.' }} />
    ${shown && html`<${EntryDialog} ...${{ store, ctx, run }} id=${shown} onClose=${() => setShown('')} />`}`;
}
