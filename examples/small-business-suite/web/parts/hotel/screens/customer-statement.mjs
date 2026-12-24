import { html, Dialog, Stack, Row, Button, DateRange, Loading, SheetRows, DataTable, CsvExport, KeyFigures, KeyFigure, useLoad, useState, money, showDate } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { customerStatement } from '../reports.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { numberColumn } from './common.mjs';

const columns = [
  { key: 'date', title: 'Day', type: 'date' }, { key: 'what', title: 'What' }, numberColumn('Number', 'number'), { key: 'guest', title: 'Guest' }, { key: 'reference', title: 'Reference' }, { key: 'due', title: 'Due', type: 'date', value: (r) => r.due || '' },
  { key: 'charge', title: 'Charged', type: 'money', value: (r) => r.charge || '' }, { key: 'payment', title: 'Paid', type: 'money', value: (r) => r.payment || '' }, { key: 'balance', title: 'Owed after', type: 'money' }];

/** What was put on account, what was paid, and what is still owed after each. */
export function StatementDialog({ store, ctx, customer, onClose }) {
  const [range, setRange] = useState({ from: `${ctx.businessDate.slice(0, 4)}-01-01`, to: ctx.businessDate });
  const [printing, setPrinting] = useState(false);
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? customerStatement(store, { customer: customer.id, ...range }, ctx) : null), [store, customer.id, range.from, range.to]);
  const s = read.value;
  if (printing && s) {
    return html`<${PrintSheet} name="statement" ...${{ store, ctx }} title="Statement of account" copyOf=${{ id: customer.id, stamp: [range, s.opening, s.rows.length, s.closing] }} onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Customer', s.name, 'strong'], customer.Company && ['Company', customer.Company], customer.Address && ['Address', customer.Address], ['Days', `${showDate(range.from)} to ${showDate(range.to)}`], [`Owed before ${showDate(range.from, 'plain')}`, money(s.opening)]]} />
      <${PaperTable} columns=${columns} rows=${s.rows} totals=${false} /><${SheetRows} rows=${[[`Owed on ${showDate(range.to, 'plain')}`, money(s.closing, { currency: true }), 'strong']]} /><//>`}<//>`;
  }
  return html`<${Dialog} open size="large" title=${`Statement of ${s?.name ?? 'account'}`} onClose=${onClose}><${Stack}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    <${Loading} of=${read}>${() => s && html`<${Stack}>
      <${KeyFigures} label="Account"><${KeyFigure} label="Owed before these days" value=${s.opening} type="money" /><${KeyFigure} label="Owed now" value=${s.closing} type="money" /><//>
      <${Row}><${Button} main icon="print" onClick=${() => setPrinting(true)}>Print the statement<//><${CsvExport} name="statement" columns=${columns} rows=${s.rows} /><//>
      <${DataTable} caption="Statement" columns=${columns} rows=${s.rows} capped=${s.capped} empty=${{ title: 'Nothing on account on these days', body: 'A bill shows here when it is paid by charging it to an account.' }} />
    <//>`}<//>
  <//><//>`;
}
