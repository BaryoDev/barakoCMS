import { html, Button, Dialog, Notice, SheetRows, Stack, showDate, useState } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';

const byName = (a, b) => a.name.localeCompare(b.name);
const amounts = [
  { key: 'code', title: 'Code', nowrap: true }, { key: 'name', title: 'Item' }, { key: 'unit', title: 'Unit' }, { key: 'here', title: 'On hand', type: 'qty' }, { key: 'cost', title: 'Cost', type: 'money' },
  { key: 'value', title: 'Value at cost', type: 'money', total: true }, { key: 'price', title: 'Price', type: 'money' }, { key: 'priceValue', title: 'Value at price', type: 'money', total: true },
];
const line = { display: 'inline-block', width: '28mm', borderBottom: '1px solid currentColor', height: '7mm' };

/** The sheet to count with. It leaves out what the program expects, so that people count and do not copy. */
export function CountSheet({ store, ctx, rows, placeName, onClose }) {
  return html`<${ReportPrint} name="stock-list" store=${store} ctx=${ctx} title="Stock count sheet" onClose=${onClose}>${() => html`<${Stack}>
    <${SheetRows} rows=${[['Place', placeName], ['Date', showDate(ctx.businessDate)], ['Items', String(rows.length)]]} />
    <table class="sheet-table"><thead><tr><th>Code</th><th>Item</th><th>Unit</th><th>Counted</th></tr></thead>
      <tbody>${[...rows].sort(byName).map((r) => html`<tr key=${r.id}><td class="is-nowrap">${r.code}</td><td>${r.name}</td><td>${r.unit}</td><td><span style=${line}></span></td></tr>`)}</tbody></table>
    <${SheetRows} rows=${[['Counted by', '______________________'], ['Checked by', '______________________']]} />
  <//>`}<//>`;
}

export function StockPrint({ store, ctx, rows, placeName, date, capped, onClose }) {
  const [kind, setKind] = useState('');
  if (!kind) {
    return html`<${Dialog} open title="What to print?" size="small" onClose=${onClose}><${Stack} tight>
      <${Button} big icon="print" onClick=${() => setKind('amounts')}>Stock list with amounts<//><${Button} big icon="print" onClick=${() => setKind('count')}>Sheet to count with<//>
      <p class="hint">Both hold the ${rows.length} items on your screen.</p><//><//>`;
  }
  if (kind === 'count') return html`<${CountSheet} ...${{ store, ctx, rows, placeName, onClose }} />`;
  return html`<${ReportPrint} name="stock-list" store=${store} ctx=${ctx} title="Stock list" onClose=${onClose}>${() => html`<${Stack}>
    <${SheetRows} rows=${[['As it stood on', showDate(date)], ['Place', placeName]]} />
    ${capped && html`<${Notice} tone="wait">This list was cut off and is not complete.<//>`}
    <${PaperTable} columns=${amounts} rows=${[...rows].sort(byName)} totals=${!capped} /><//>`}<//>`;
}
