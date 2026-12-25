import { html, Button, Columns, DataTable, DateRange, KeyFigure, KeyFigures, Loading, Notice, Panel, Screen, Select, SheetRows, Stack, TextInput, matchOptions, money, showDate, useKept, useLoad, useState } from '../../../shell/kit.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';
import { SaleTag, plural, withoutVat } from './common.mjs';
import { isCounted, isNumberLike, salesNumbered, salesOf, totalsOf } from './sale-data.mjs';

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

/** A number typed in full, or its last digits, is looked for on every day: whoever has the slip in hand does not know the day. */
function OtherDays({ store, ctx, typed, shown, navigate }) {
  const number = isNumberLike(typed) ? typed.trim() : '';
  const read = useLoad(async () => (number ? { number, rows: await salesNumbered(store, number, ctx.businessDate) } : null), [store, number]);
  if (!number || read.value?.number !== number) return null;
  const rows = read.value.rows.filter((row) => !shown.some((r) => r.id === row.id));
  if (rows.length === 0) return shown.length > 0 ? null : html`<${Notice} tone="info" title=${`No sale has the number ${number}`}>All days were searched. Type the whole number as it stands on the slip, or its last digits.<//>`;
  return html`<${Panel} title=${rows.length === 1 ? 'Found on another day' : 'Found on other days'}><${DataTable} caption="Found on other days" columns=${[COLUMNS[0], { key: 'BusinessDate', title: 'Day', type: 'date' }, ...COLUMNS.slice(1, 6).map((c) => ({ ...c, total: undefined }))]} rows=${rows} onOpen=${(row) => navigate('pos-sale', { id: row.id })} openLabel="Open sale" /><//>`;
}

const textOf = (columns) => (row) => columns.map((c) => cellValue(c, row)).filter((x) => x !== null && x !== undefined && x !== '').join(' ');
const matching = (rows, columns, typed) => (typed.trim() ? matchOptions(rows.map((row) => ({ id: row.id, title: textOf(columns)(row), row })), typed).map((o) => o.row) : rows);

export function Sales({ store, ctx, navigate }) {
  const [range, setRange] = useKept('range', { from: ctx.businessDate, to: ctx.businessDate });
  const [chosen, setChosen] = useKept('chosen', {});
  const [typed, setTyped] = useKept('typed', '');
  const [showing, setShowing] = useState(false);
  const [printing, setPrinting] = useState(false);
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? salesOf(store, range) : { rows: [] }), [store, range.from, range.to]);
  const all = read.value?.rows ?? [];
  const picked = all.filter((row) => FILTERS.every(([key]) => !chosen[key] || partsOf(row, key).includes(chosen[key])));
  const columns = columnsFor(picked, read.value?.saysVat);
  const rows = matching(picked, columns, typed);
  const used = FILTERS.filter(([key]) => chosen[key]);
  const t = totalsOf(picked);
  return html`<${Screen} title="Sales" wide more=${html`<${Button} icon="print" disabled=${picked.length === 0} onClick=${() => setPrinting(true)}>Print the list<//><${Button} icon="search" aria-expanded=${showing ? 'true' : 'false'} onClick=${() => setShowing(!showing)}>Filter${used.length ? ` (${used.length})` : ''}<//>`}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    ${showing && html`<${Columns} min=${170}>${FILTERS.map(([key, label]) => html`<${Select} key=${key} label=${label} options=${choicesIn(all, key)} value=${chosen[key] ?? ALL} onValue=${(value) => setChosen({ ...chosen, [key]: value })} />`)}<//>`}
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${read.value.capped ? html`<${Notice} tone="wait" title="Too many sales to show at once">Choose fewer days. The totals are left out because they would be wrong.<//>` : html`<${Figures} rows=${picked} />`}
      <div style=${{ maxWidth: '460px' }}><${TextInput} label="Search" hideLabel value=${typed} onValue=${setTyped} placeholder="Search, or a sale number of any day" /></div>
      <${OtherDays} ...${{ store, ctx, typed, navigate }} shown=${rows} />
      <${ListTable} caption="Sales" search=${false} file=${`sales-${range.from}-to-${range.to}`} columns=${columns} rows=${rows} sort="-at" capped=${read.value.capped} onOpen=${(row) => navigate('pos-sale', { id: row.id })} openLabel="Open sale"
        empty=${typed.trim() ? { title: 'Nothing on these days matches', body: 'Type less, check the spelling, or choose other days.' } : { title: used.length ? 'No sale matches the filter' : 'No sales on these days', body: used.length ? 'Choose All in the filter to see the rest.' : 'Choose other days to see more.' }} />
    <//>`}<//>
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="sales-list" title="Sales" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Days', `${showDate(range.from)} to ${showDate(range.to)}`], ...used.map(([key, label]) => [label, chosen[key]]), ['Sales', String(t.count)], t.returns > 0 && ['Returns', String(t.returns)], ['Total', money(t.total), 'strong'], ...t.methods.map(([name, amount]) => [name, money(amount)])]} />
      <${PaperTable} columns=${columns} rows=${picked} totals=${!read.value.capped} /><//>`}<//>`}
  <//>`;
}
