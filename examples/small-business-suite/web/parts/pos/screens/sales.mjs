import { html, Button, Columns, DateRange, KeyFigure, KeyFigures, Loading, Notice, Screen, Select, SheetRows, Stack, money, showDate, useLoad, useState } from '../../../shell/kit.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { SaleTag, plural, withoutVat } from './common.mjs';
import { isCounted, salesOf, totalsOf } from './sale-data.mjs';

const ALL = '';
const FILTERS = [['cashier', 'Cashier'], ['customer', 'Customer'], ['methods', 'Paid by'], ['status', 'Status'], ['delivery', 'Delivery']];

/** A sale that does not count keeps its amount beside its status, so that no column of figures can add it up. */
const counted = (value) => (row) => (isCounted(row) ? value(row) : '');
const COLUMNS = [
  { key: 'Number', title: 'Sale', value: (r) => r.Number ?? 'Not sent yet' }, { key: 'at', title: 'Time', type: 'datetime' }, { key: 'total', title: 'Total', type: 'money', total: true, value: counted((r) => r.total) },
  { key: 'status', title: 'Status', value: (r) => (isCounted(r) ? r.status : `${r.status}, ${money(r.total)}`), render: (r) => html`<${SaleTag} sale=${r} />${!isCounted(r) && html` <s>${money(r.total)}</s>`}` },
  { key: 'customer', title: 'Customer', value: (r) => r.customer || 'Walk-in' }, { key: 'methods', title: 'Paid by' }, { key: 'items', title: 'Items', type: 'qty', value: counted((r) => r.items) }, { key: 'cashier', title: 'Cashier' },
  { key: 'discount', title: 'Discount', type: 'money', total: true, value: counted((r) => r.discount) }, { key: 'vat', title: 'VAT', type: 'money', total: true, value: counted((r) => r.vat) },
];

const DELIVERY = { key: 'delivery', title: 'Delivery', value: (r) => (r.DeliverTo ? ['For delivery', r.DeliverOn && showDate(r.DeliverOn, 'short')].filter(Boolean).join(', ') : '') };
const columnsFor = (rows, saysVat) => withoutVat(rows.some((r) => r.DeliverTo) ? [...COLUMNS, DELIVERY] : COLUMNS, saysVat);

const partsOf = (row, key) => (key === 'methods' ? row.methods.split(', ') : [key === 'customer' ? row.customer || 'Walk-in' : row[key]]);
const choicesIn = (rows, key) => [{ value: ALL, label: 'All' }, ...[...new Set(rows.flatMap((row) => partsOf(row, key)))].filter(Boolean).sort().map((value) => ({ value, label: value }))];

function Figures({ rows }) {
  const t = totalsOf(rows);
  return html`<${KeyFigures} label="Totals"><${KeyFigure} label="Sales" value=${t.count} note=${t.returns ? plural(t.returns, 'return') : undefined} /><${KeyFigure} label="Total" type="money" value=${t.total} />
    ${t.methods.map(([name, amount]) => html`<${KeyFigure} key=${name} label=${name} type="money" value=${amount} />`)}<//>`;
}

export function Sales({ store, ctx, navigate }) {
  const [range, setRange] = useState({ from: ctx.businessDate, to: ctx.businessDate });
  const [chosen, setChosen] = useState({});
  const [showing, setShowing] = useState(false);
  const [printing, setPrinting] = useState(false);
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? salesOf(store, range) : { rows: [] }), [store, range.from, range.to]);
  const all = read.value?.rows ?? [];
  const rows = all.filter((row) => FILTERS.every(([key]) => !chosen[key] || partsOf(row, key).includes(chosen[key])));
  const used = FILTERS.filter(([key]) => chosen[key]);
  const t = totalsOf(rows);
  return html`<${Screen} title="Sales" wide more=${html`<${Button} icon="print" disabled=${rows.length === 0} onClick=${() => setPrinting(true)}>Print the list<//><${Button} icon="search" aria-expanded=${showing ? 'true' : 'false'} onClick=${() => setShowing(!showing)}>Filter${used.length ? ` (${used.length})` : ''}<//>`}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    ${showing && html`<${Columns} min=${170}>${FILTERS.map(([key, label]) => html`<${Select} key=${key} label=${label} options=${choicesIn(all, key)} value=${chosen[key] ?? ALL} onValue=${(value) => setChosen({ ...chosen, [key]: value })} />`)}<//>`}
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${read.value.capped ? html`<${Notice} tone="wait" title="Too many sales to show at once">Choose fewer days. The totals are left out because they would be wrong.<//>` : html`<${Figures} rows=${rows} />`}
      <${ListTable} caption="Sales" file=${`sales-${range.from}-to-${range.to}`} columns=${columnsFor(rows, read.value.saysVat)} rows=${rows} sort="-at" capped=${read.value.capped} onOpen=${(row) => navigate('pos-sale', { id: row.id })} openLabel="Open sale"
        empty=${{ title: used.length ? 'No sale matches the filter' : 'No sales on these days', body: used.length ? 'Choose All in the filter to see the rest.' : 'Choose other days to see more.' }} />
    <//>`}<//>
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="sales-list" title="Sales" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Days', `${showDate(range.from)} to ${showDate(range.to)}`], ...used.map(([key, label]) => [label, chosen[key]]), ['Sales', String(t.count)], t.returns > 0 && ['Returns', String(t.returns)], ['Total', money(t.total), 'strong'], ...t.methods.map(([name, amount]) => [name, money(amount)])]} />
      <${PaperTable} columns=${columnsFor(rows, read.value.saysVat)} rows=${rows} totals=${!read.value.capped} /><//>`}<//>`}
  <//>`;
}
