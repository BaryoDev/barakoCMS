import { html, Button, DateRange, Dialog, Facts, DataTable, Loading, Notice, SheetRows, SheetTable, Stack, Tabs, showDate, showTime, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint, useDays } from '../../hotel/screens/report-kit.mjs';
import { approverIn, withoutApprover } from '../../hotel/commands/approvals.mjs';
import { MOVES, NO_NUMBER, Page, named, plural, reasonText } from './common.mjs';
import { readAdjustments } from './data.mjs';
import { List } from './list.mjs';
import { Signatures } from './order.mjs';

const why = (r) => (r.alone ? `Nothing explains it: ${MOVES[r.kind].toLowerCase()}` : r.kind === 'Adjust' ? reasonText(r.reason) : MOVES[r.kind]);
const unexplained = (v) => v.lines.filter((r) => r.alone).length;
const noteOf = (r) => withoutApprover(r.note);
const plain = { sort: false };
const day = { key: 'date', title: 'Day', type: 'date' };
/** A correction from before corrections had numbers is known by its time. */
export const paperName = (r) => r.number || (r.kind === 'Count' ? NO_NUMBER : `Correction, ${showTime(r.at, 'time')}`);
const paper = { key: 'number', title: 'Number', nowrap: true, value: paperName };
const value = { key: 'value', title: 'Value', type: 'money', total: true };
const papers = [paper, day, { key: 'why', title: 'Reason', value: why }, { key: 'count', title: 'Items changed', type: 'number', total: true }, value, { key: 'person', title: 'By' }, { key: 'place', title: 'Place', desk: true }, { key: 'note', title: 'Note', value: noteOf, wrap: true, desk: true }];
const steps = [{ key: 'before', title: 'Before', type: 'qty' }, { key: 'after', title: 'After', type: 'qty' }, { key: 'qty', title: 'Difference', type: 'qty' }, { key: 'cost', title: 'Cost', type: 'money' }, value];
const lines = [{ key: 'name', title: 'Item', wrap: true }, day, paper, ...steps, { key: 'why', title: 'Reason', value: why }, { key: 'person', title: 'By' }];

export function Adjustments({ store, ctx, navigate }) {
  const [range, setRange] = useDays(ctx);
  const [tab, setTab] = useKept('tab', 'papers');
  const [open, setOpen] = useState(null);
  const [printing, setPrinting] = useState('');
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? readAdjustments(store, range) : null), [store, range.from, range.to]);
  const alone = read.value ? unexplained(read.value) : 0;
  const rows = read.value?.[tab] ?? [];
  const columns = tab === 'papers' ? papers : lines;
  const find = (r) => read.value.papers.find((p) => p.id === (r.paper && tab === 'lines' ? r.paper : r.id));
  return html`<${Page} title="Past counts and corrections" sub="Every time the stock was changed without a sale or a delivery"
    more=${html`<${Button} icon="print" disabled=${!read.value} onClick=${() => setPrinting('list')}>Print the list<//>${store.can('create', 'stockMove') && html`<${Button} onClick=${() => navigate('inventory-adjust')}>Correct the stock<//>`}`}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    <${Loading} of=${read}>${() => read.value && html`${alone > 0 && html`<${Notice} tone="wait">${plural(alone, 'change')} of the stock ${alone === 1 ? 'has' : 'have'} nothing that explains ${alone === 1 ? 'it' : 'them'}: goods moved to nowhere, or a voided sale that was never voided. Ask who did it, then count the item.<//>`}<${Tabs} label="Show" value=${tab} onValue=${setTab} tabs=${[{ id: 'papers', title: 'By paper', count: read.value.papers.length }, { id: 'lines', title: 'By item', count: read.value.lines.length }]}>
      <${List} key=${tab} file=${`adjustments-${tab}-${range.from}-to-${range.to}`} caption="Counts and corrections" columns=${columns} rows=${rows} capped=${read.value.capped} onOpen=${(r) => setOpen(find(r))} empty=${{ title: 'Nothing was corrected on these days', body: 'Choose other days to see more.' }} /><//>`}<//>
    ${open && !printing && html`<${Dialog} open size="large" title=${open.kind === 'Count' ? named('Count', open.number) : open.number ? `Correction ${open.number}` : 'Correction'} onClose=${() => setOpen(null)} footer=${html`${open.kind === 'Count' && html`<${Button} onClick=${() => navigate('inventory-count', { id: open.id })}>Open the count<//>`}<${Button} icon="print" onClick=${() => setPrinting('one')}>Print<//>`}>
      <${Stack}><${Facts} items=${[['Day', showDate(open.date)], ['Place', open.place], ['Reason', why(open)], open.kind === 'Count' ? ['Counted by', open.counter || '-'] : ['By', open.person || '-'], open.kind === 'Count' && ['Posted by', open.poster || '-'], ['Note', noteOf(open) || '-']]} /><${DataTable} caption="Items changed" columns=${[{ key: 'name', title: 'Item', wrap: true }, ...steps].map((c) => ({ ...c, ...plain }))} rows=${open.lines} /><//>
    <//>`}
    ${printing === 'one' && html`<${ReportPrint} name="adjustment" store=${store} ctx=${ctx} title=${open.kind === 'Count' ? 'Stock count' : 'Stock correction'} number=${open.number} onClose=${() => setPrinting('')}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Day', showDate(open.date)], ['Place', open.place], ['Reason', why(open)], noteOf(open) && ['Note', noteOf(open)]]} /><${SheetTable} columns=${[{ key: 'code', title: 'Code', nowrap: true }, { key: 'name', title: 'Item' }, ...steps]} rows=${open.lines} />
      <${Signatures} who=${open.kind === 'Count' ? [['Counted by', open.counter], ['Posted by', open.poster]] : [['Done by', open.person], ['Approved by', approverIn(open.note)]]} /><//>`}<//>`}
    ${printing === 'list' && html`<${ReportPrint} name="adjustments-list" store=${store} ctx=${ctx} title="Counts and corrections" onClose=${() => setPrinting('')}>${() => html`<${Stack}><${SheetRows} rows=${[['Days', `${showDate(range.from)} to ${showDate(range.to)}`]]} />
      ${read.value.capped && html`<${Notice} tone="wait">This list was cut off. Choose fewer days.<//>`}<${PaperTable} columns=${lines} rows=${read.value.lines} totals=${!read.value.capped} /><//>`}<//>`}
  <//>`;
}
