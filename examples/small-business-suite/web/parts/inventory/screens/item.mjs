import { html, Button, Columns, DataTable, DateRange, Facts, KeyFigure, KeyFigures, Loading, Notice, Panel, SheetRows, SheetTable, Stack, Tabs, CsvExport, addDays, money, qty, showDate, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { priceHistory, stockCard } from '../reports.mjs';
import { MOVES, Page, inLarger, plural, numberColumn, reasonText, useNarrow } from './common.mjs';
import { lastCosts, readReceipts, readStock } from './data.mjs';
import { ItemDialog } from './item-dialog.mjs';
import { ShortTable } from './list.mjs';
import { PriceDialog, percent } from './price-dialog.mjs';
import { SuggestedPrices } from './suggested-prices.mjs';

const what = (r) => [MOVES[r.kind] ?? r.kind, r.reason && reasonText(r.reason).toLowerCase()].filter(Boolean).join(', ');
const columns = [
  { key: 'date', title: 'Day', type: 'date', sort: false }, { key: 'what', title: 'What', value: what, sort: false }, { key: 'number', title: 'Paper', sort: false }, { key: 'in', title: 'In', type: 'qty', value: (r) => r.in || '', sort: false }, { key: 'out', title: 'Out', type: 'qty', value: (r) => r.out || '', sort: false },
  { key: 'balance', title: 'Left', type: 'qty', sort: false }, { key: 'note', title: 'Note', wrap: true, sort: false },
];

const phoneColumns = [
  columns[0], { key: 'what', title: 'What', value: (r) => [what(r), r.number].filter(Boolean).join(', '), render: (r) => html`<span>${what(r)} ${r.number}${r.note && html`<br /><small class="hint">${r.note}</small>`}</span>`, sort: false },
  { key: 'moved', title: 'In or out', value: (r) => (r.in ? `+${qty(r.in)}` : `-${qty(r.out)}`), sort: false }, columns.find((c) => c.key === 'balance'),
];

const priceColumns = (item) => [
  { key: 'date', title: 'Day', type: 'date' }, { key: 'unit', title: 'For one', value: (r) => r.unit || item.Unit }, { key: 'cost', title: 'Cost', type: 'money' }, { key: 'markup', title: 'Mark-up', value: (r) => percent(r.markup) },
  { key: 'priceBefore', title: 'Price before', type: 'money', desk: true }, { key: 'price', title: 'Price', type: 'money' }, { key: 'staff', title: 'By', desk: true }, { key: 'reason', title: 'Reason', wrap: true, desk: true },
];

async function readItem(store, id) {
  const [{ rows, lists }, receipts] = await Promise.all([readStock(store, {}), readReceipts(store)]);
  const entry = await store.get(id);
  if (entry?.type?.toLowerCase() !== 'item') return null;
  const bought = receipts.rows.filter((r) => !r.isReturn).flatMap((r) => r.lines.filter((line) => line.Item === id).map((line) => ({ ...line, supplierName: r.supplierName, number: r.Number, receipt: r.id })));
  return { row: rows.find((r) => r.id === id) ?? null, item: { ...entry.data, id }, lists, prices: (await priceHistory(store, { item: id })).rows, bought: bought.slice(0, 10), lastCost: lastCosts(bought).get(id) ?? null };
}

export function Item({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readItem(store, params.id), [store, params.id]);
  const [changing, setChanging] = useState('');
  if (read.value === null && !read.loading && !read.error) return html`<${Page} title="Stock card"><${Notice} tone="wait" title="This item is not here" action=${html`<${Button} onClick=${() => navigate('inventory-stock')}>See all stock<//>`} /><//>`;
  const { item, row } = read.value ?? {};
  const maySetPrice = store.can('update', 'item') && store.can('create', 'itemPrice');
  const mayMove = store.can('create', 'stockMove') && store.can('create', 'receipt');
  return html`<${Page} title=${item?.Name ?? 'Stock card'} sub=${item && [item.Code, item.Barcode, row?.category].filter(Boolean).join(', ')}
    main=${mayMove && row && html`<${Button} main onClick=${() => navigate('inventory-adjust', { item: item.id, location: params.location }, { once: true })}>Correct the stock<//>`}
    more=${html`<${Button} icon="left" onClick=${() => navigate('inventory-stock')}>All stock<//>${item && store.can('update', 'item') && html`<${Button} icon="edit" onClick=${() => setChanging('item')}>Change the item<//>`}${item && (maySetPrice || store.can('create', 'priceSuggestion')) && html`<${Button} onClick=${() => setChanging('price')}>${maySetPrice ? 'Set the price' : 'Suggest a price'}<//>`}`}>
    <${Loading} of=${read}>${() => item && html`<${Stack}><${SuggestedPrices} ...${{ store, ctx, run }} item=${item.id} /><${Card} ...${{ store, ctx, navigate, params }} ...${read.value} /><//>`}<//>
    ${changing === 'item' && html`<${ItemDialog} ...${{ store, ctx, run, id: params.id }} onClose=${() => setChanging('')} />`}
    ${changing === 'price' && html`<${PriceDialog} ...${{ store, ctx, run, item, units: read.value.lists.units }} onSaved=${read.reload} onClose=${() => setChanging('')} />`}
  <//>`;
}

function Card({ store, ctx, navigate, params, item, row, lists, bought, lastCost, prices }) {
  const start = params.location || Object.keys(row?.by ?? {}).find((id) => id === lists.home) || Object.keys(row?.by ?? {})[0] || lists.home;
  const [place, setPlace] = useKept('place', start);
  const units = lists.units.filter((u) => u.Item === item.id);
  if (!row) return html`<${Notice} tone="info" title="No stock is kept of this item">Turn on "Keep stock of this item" under Change the item.<//>`;
  return html`<${Stack}>
    <${KeyFigures} label="Now"><${KeyFigure} label="On hand, all places" value=${`${qty(row.here)} ${item.Unit}`} tone=${row.mark?.tone === 'info' ? undefined : row.mark?.tone} note=${[row.mark?.words, inLarger(row.here, item, lists.units)].filter(Boolean).join(', ')} />
      <${KeyFigure} label="Still to come" value=${qty(row.onOrder)} note="On approved orders" /><${KeyFigure} label="Average cost" type="money" value=${row.cost} note=${lastCost === null ? '' : `Last bought at ${money(lastCost)}`} /><${KeyFigure} label="Value at cost" type="money" value=${row.value} /><//>
    <${Facts} items=${[['Price', item.Price ? money(item.Price, { currency: true }) : 'No price'], ['Low at', row.reorderLevel === null ? 'Not set' : `${qty(row.reorderLevel)} ${item.Unit}`], ['Other units', units.length ? units.map((u) => `1 ${u.Name} contains ${qty(u.Factor)} ${item.Unit}`).join('; ') : 'None'], row.reserved > 0 && ['Kept for layaways', qty(row.reserved)]]} />
    <${Tabs} label="Places" value=${place} onValue=${setPlace} tabs=${lists.places.map((p) => ({ id: p.id, title: p.Name, count: qty(row.by[p.id] ?? 0) }))}>
      <${Moves} key=${place} ...${{ store, ctx, item, place }} />
    <//>
    <${Panel} title="Last deliveries"><${DataTable} caption="Last deliveries" rows=${bought} onOpen=${(r) => navigate('inventory-receipt', { id: r.receipt })} empty=${{ title: 'Never bought through here', body: 'Deliveries of this item will be listed here.' }}
      columns=${[numberColumn('Delivery', 'number'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'supplierName', title: 'Supplier' }, { key: 'Qty', title: 'Quantity', type: 'qty' }, { key: 'Unit', title: 'Unit' }, { key: 'UnitCost', title: 'Cost each', type: 'money' }]} /><//>
    ${prices.length > 0 && html`<${Panel} title="Prices set before"><${ShortTable} caption="Prices set before" rows=${prices} columns=${priceColumns(item)} /><//>`}
  <//>`;
}

function Moves({ store, ctx, item, place }) {
  const [range, setRange] = useKept('range', { from: addDays(ctx.businessDate, -29), to: ctx.businessDate });
  const [printing, setPrinting] = useState(false);
  const narrow = useNarrow();
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? stockCard(store, { item: item.id, location: place, ...range }) : null), [store, item.id, place, range.from, range.to]);
  const card = read.value;
  const sums = card && [['Days', `${showDate(range.from)} to ${showDate(range.to)}`], [`At the start`, `${qty(card.opening.qty)} ${item.Unit}`], ['At the end', `${qty(card.closing.qty)} ${item.Unit}`]];
  return html`<${Stack}>
    <${Columns} min=${300}><${DateRange} label="Days" value=${range} onValue=${setRange} /><//>
    <${Loading} of=${read}>${() => card && html`<${Stack}>
      <p>At the start <strong>${qty(card.opening.qty)}</strong>, at the end <strong>${qty(card.closing.qty)} ${item.Unit}</strong>, ${plural(card.rows.length, 'movement')}.</p>
      <div class="row"><${Button} icon="print" onClick=${() => setPrinting(true)}>Print the card<//><${CsvExport} name=${`stock-card-${item.Code}`} columns=${columns} rows=${card.rows} capped=${card.capped} /></div>
      <${DataTable} caption=${`Movements of ${item.Name}`} phone="cards" columns=${narrow ? phoneColumns : columns} rows=${[...card.rows].reverse()} capped=${card.capped} empty=${{ title: 'Nothing moved on these days', body: 'Choose other days to see more.' }} />
    <//>`}<//>
    ${printing && html`<${ReportPrint} name="stock-card" store=${store} ctx=${ctx} title="Stock card" number=${`${item.Code} ${item.Name}, ${card.location.Name}`} onClose=${() => setPrinting(false)}>${() => html`<${Stack}><${SheetRows} rows=${sums} /><${SheetTable} columns=${columns} rows=${card.rows} /><//>`}<//>`}
  <//>`;
}
