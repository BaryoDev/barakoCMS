import { html, Button, Choice, CsvExport, DateInput, KeyFigure, KeyFigures, Loading, Notice, Select, Stack, StatusTag, Tabs, matchOptions, showDate, qty, sum, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { useKeeping } from '../../shared/keep-balances.mjs';
import { NoPlaces, Page, PlaceSelect, asOptions, below, nameIn, plural, useNarrow } from './common.mjs';
import { readStock } from './data.mjs';
import { Filters } from './filters.mjs';
import { ItemDialog } from './item-dialog.mjs';
import { ShortTable } from './list.mjs';
import { StockPrint } from './stock-print.mjs';
import { SuggestedPrices } from './suggested-prices.mjs';

const amount = (row, value = row.here, note = row.larger) => html`<span>${qty(value)} ${row.unit}${note && html`<br /><small class="hint">${note}</small>`}</span>`;
const Mark = ({ row }) => row.mark && html`<${StatusTag} tone=${row.mark.tone}>${row.mark.words}<//>`;
const itemColumn = { key: 'name', title: 'Item', wrap: true };
const mark = { key: 'mark', title: 'Mark', value: (r) => r.mark?.words ?? '', render: (r) => html`<${Mark} row=${r} />` };
const code = { key: 'code', title: 'Code', desk: true };

function quantityColumns(places, location, narrow, rows) {
  const spread = !location && places.length > 1 && places.length <= 4 ? places : [];
  const where = (r) => spread.filter((p) => r.by[p.id]).map((p) => `${p.Name} ${qty(r.by[p.id])}`);
  const onPhone = (r) => html`<${Mark} row=${r} /> ${amount(r, r.here, where(r).length > 1 ? where(r).join(', ') : r.larger)}`;
  const coming = rows.some((r) => r.onOrder !== 0) ? [{ key: 'onOrder', title: 'On order', type: 'qty' }, { key: 'expected', title: 'Expected', type: 'qty', desk: true }] : [];
  return [itemColumn, { ...mark, desk: true }, { key: 'here', title: spread.length ? 'In all' : 'On hand', type: 'qty', render: (r) => (narrow ? onPhone(r) : amount(r)) }, ...spread.map((p) => ({ key: `by.${p.id}`, title: p.Name, type: 'qty', value: (r) => r.by[p.id] ?? 0, desk: true })), ...coming, { key: 'reorderLevel', title: 'Low at', type: 'qty' }, code];
}
const worthColumns = [itemColumn, { key: 'here', title: 'On hand', type: 'qty', render: (r) => amount(r, r.here, '') }, { key: 'value', title: 'Value at cost', type: 'money', total: true }, { key: 'priceValue', title: 'Value at price', type: 'money', total: true }, { key: 'cost', title: 'Average cost', type: 'money', desk: true }, { key: 'price', title: 'Price', type: 'money', desk: true }, code];

/** On the screen the unit stands beside each amount. A spreadsheet needs it in a column of its own. */
const withUnit = (columns) => columns.flatMap((c) => (c.key === 'here' ? [c, { key: 'unit', title: 'Unit' }] : [c]));

export function Stock({ store, ctx, run, navigate }) {
  const [location, setLocation] = useKept('location', '');
  const [category, setCategory] = useKept('category', '');
  const [date, setDate] = useKept('date', '');
  const [show, setShow] = useKept('show', 'all');
  const [find, setFind] = useKept('find', '');
  const [tab, setTab] = useKept('tab', 'many');
  const [dialog, setDialog] = useState('');
  const narrow = useNarrow();
  const past = date && date < ctx.businessDate ? date : undefined;
  const read = useLoad(() => readStock(store, { location: location || undefined, date: past }), [store, location, past]);
  useKeeping(store, ctx, read.value);
  const value = read.value;
  const inCategory = (value?.rows ?? []).filter((r) => !category || r.categoryId === category);
  const low = inCategory.filter((r) => r.isLow);
  const under = inCategory.filter((r) => below(r.here));
  const wanted = { all: inCategory, low, below: under }[show];
  const rows = find.trim() ? matchOptions(wanted.map((row) => ({ id: row.id, title: row.name, code: row.code, search: `${row.barcode} ${row.boxes} ${row.category}`, row })), find).map((o) => o.row) : wanted;
  const places = value?.lists.places ?? [];
  const columns = tab === 'many' ? quantityColumns(places, location, narrow, rows) : worthColumns;
  const placeName = location ? nameIn(places, location) : 'All places';
  const mayMove = store.can('create', 'stockMove') && store.can('create', 'receipt');
  return html`<${Page} title="Stock on hand" sub=${past ? `As it stood at the end of ${showDate(past)}` : 'What is there now, by place'}
    main=${mayMove && html`<${Button} main icon="stock" hotkey="F2" onClick=${() => navigate('inventory-receive')}>Receive a delivery<//>`}
    more=${html`${mayMove && html`<${Button} onClick=${() => navigate('inventory-count')}>Count stock<//>`}<${Button} icon="print" disabled=${!value} onClick=${() => setDialog('print')}>Print<//>${store.can('create', 'item') && html`<${Button} icon="plus" disabled=${!value} onClick=${() => setDialog('item')}>New item<//>`}`}>
    <${Loading} of=${read}>${() => places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${Stack}>
      <${SuggestedPrices} ...${{ store, ctx, run }} />
      <${Filters} find=${find} setFind=${setFind} chosen=${[placeName, category && nameIn(value.categories, category), past && `at the end of ${showDate(past, 'short')}`].filter(Boolean).join(', ')} tools=${html`<${CsvExport} name=${`stock-list-${past ?? ctx.businessDate}`} columns=${withUnit(columns)} rows=${rows} />`}>
        <${PlaceSelect} all places=${places} value=${location} onValue=${setLocation} />
        <${Select} label="Category" value=${category} onValue=${setCategory} options=${[{ value: '', label: 'All categories' }, ...asOptions(value.categories)]} />
        <${DateInput} label="As it stood on" max=${ctx.businessDate} value=${date || ctx.businessDate} onValue=${setDate} />
      <//>
      <${Choice} label="Show" hideLabel value=${show} onValue=${setShow} options=${[{ value: 'all', label: 'All', note: plural(inCategory.length, 'item') }, { value: 'low', label: 'Low or none', note: plural(low.length, 'item') }, { value: 'below', label: 'Below zero', note: plural(under.length, 'item') }]} />
      ${show === 'low' && low.length > 0 && !past && html`<${Notice} tone="wait" title=${`${plural(low.length, 'item')} to buy soon`} action=${html`<${Button} onClick=${() => navigate('inventory-reorder')}>Make the orders<//>`}>What is already on order is taken into account there.<//>`}
      ${show === 'below' && under.length > 0 && html`<${Notice} tone="bad" title="More was sold than was there">Usually a delivery was not entered yet. Enter it, or count the item.<//>`}
      <${Tabs} label="Figures" value=${tab} onValue=${setTab} tabs=${[{ id: 'many', title: 'How many' }, { id: 'worth', title: 'What it is worth' }]}>
        <${Stack}>
          ${tab === 'worth' && html`<${KeyFigures} label="Value"><${KeyFigure} label="Value at cost" type="money" value=${sum(rows.map((r) => r.value))} note=${placeName} /><${KeyFigure} label="Value at price" type="money" value=${sum(rows.map((r) => r.priceValue))} note="What it would sell for" /><//>`}
          <${ShortTable} key=${tab} caption=${`Stock, ${placeName}`} columns=${columns} rows=${rows} sort="name" openLabel="Open the stock card of" onOpen=${(r) => navigate('inventory-item', { id: r.id, location })}
            empty=${find ? { title: 'Nothing matches', body: 'Type less, or check the spelling.' } : show === 'all' ? { title: 'No items are kept in stock yet', body: 'Add an item, or turn on "Keep stock" for one you have.' } : { title: show === 'low' ? 'Nothing is low' : 'Nothing is below zero', body: 'Choose All to see every item.' }} />
        <//>
      <//>
    <//>`}<//>
    ${dialog === 'print' && html`<${StockPrint} ...${{ store, ctx, rows, placeName, date: past ?? ctx.businessDate }} onClose=${() => setDialog('')} />`}
    ${dialog === 'item' && html`<${ItemDialog} ...${{ store, ctx, run }} onClose=${() => setDialog('')} />`}
  <//>`;
}
