import { html, Screen, Tabs, TextInput, QuantityInput, StatusTag, Button, useKept, useLoad, useState, dec, qty, sum } from '../../../shell/kit.mjs';
import { costsWithoutVat } from '../../inventory/item-costs.mjs';
import { isManager } from './common.mjs';
import { SetupList } from './setup-list.mjs';
import { itemFields, itemForm, checkItem, saveItem } from './setup-item-form.mjs';
import { profitOf } from './item-price.mjs';
import { LoadItems } from './setup-items-file.mjs';

const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();

const nameIn = (list, id) => list?.find((x) => x.id === id)?.Name ?? '';
const onHand = (lists, item) => {
  if (!item.TrackStock) return null;
  const levels = (lists.stockLevel ?? []).filter((l) => l.Item === item.id);
  return sum(levels.map((l) => l.Balance ?? 0)).toString();
};

/** The barcode of a box finds the item in it. */
const boxBarcodes = (item, lists) => (lists.itemUnit ?? []).filter((unit) => unit.Item === item.id).map((unit) => `${unit.Name} ${unit.Barcode ?? ''}`).join(' ');

const columns = (noVat) => (lists) => {
  const profit = (r) => profitOf(r, lists, noVat);
  return [
    { key: 'Name', title: 'Item' }, { key: 'Code', title: 'Code' }, { key: 'Barcode', title: 'Barcode' }, { key: 'Category', title: 'Category', value: (r) => nameIn(lists.itemCategory, r.Category) },
    { key: 'Unit', title: 'Unit' }, { key: 'Cost', title: 'Cost', type: 'money' }, { key: 'markup', title: 'Mark-up %', type: 'number', value: (r) => profit(r).markup },
    { key: 'Price', title: 'Price', type: 'money' }, { key: 'profit', title: 'Profit', type: 'money', value: (r) => profit(r).amount },
    { key: 'onHand', title: 'On hand', type: 'qty', value: (r) => onHand(lists, r), render: (r) => stockText(onHand(lists, r), r) },
  ];
};
function stockText(amount, item) {
  if (amount === null) return '-';
  const low = item.ReorderLevel !== undefined && item.ReorderLevel !== null && dec(amount).cmp(dec(item.ReorderLevel)) <= 0;
  return low ? html`<${StatusTag} tone="wait">${qty(amount)}, low<//>` : qty(amount);
}

const paper = (lists) => [
  { key: 'Code', title: 'Code' }, { key: 'Barcode', title: 'Barcode' }, { key: 'Name', title: 'Item' }, { key: 'Category', title: 'Category', value: (r) => nameIn(lists.itemCategory, r.Category) }, { key: 'Unit', title: 'Unit' },
  { key: 'Cost', title: 'Cost', type: 'money' }, { key: 'Price', title: 'Price', type: 'money' }, { key: 'ReorderLevel', title: 'Low at', type: 'qty' }];

const categories = {
  type: 'itemCategory', title: 'Categories', one: 'a category', sort: 'Sort',
  columns: () => [{ key: 'Name', title: 'Category' }, { key: 'Sort', title: 'Order', type: 'number' }],
  toForm: (r) => ({ Name: r?.Name ?? '', Sort: String(r?.Sort ?? '') }),
  toData: (v) => ({ Name: v.Name.trim(), Sort: v.Sort === '' ? undefined : Number(v.Sort) }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another category has this name.' }),
  fields: (form) => html`<${TextInput} label="Name" required ...${form.field('Name')} /><${QuantityInput} label="Order in lists" places=${0} hint="A lower number comes first." ...${form.field('Sort')} />`,
};

/** Says only what this business has. One that does not say which parts it uses has all of them. */
function subOf(parts = ['hotel', 'pos', 'inventory']) {
  const [desk, till, stock] = ['hotel', 'pos', 'inventory'].map((part) => parts.includes(part));
  const what = desk ? 'Everything you sell besides rooms' : till ? 'Everything you sell' : 'Everything you buy, use or sell';
  const sharing = [desk && 'desk', till && 'till', stock && 'stock'].filter(Boolean);
  return `${what}: goods, services and materials.${sharing.length > 1 ? ` One list for the ${sharing.join(', the ').replace(/, (?=[^,]*$)/, ' and ')}.` : ''}`;
}

export function SetupItems(props) {
  const { store, ctx, run } = props;
  const [tab, setTab] = useKept('tab', 'items');
  const [loading, setLoading] = useState(null);
  const { value: noVat } = useLoad(() => costsWithoutVat(store), [store]);
  return html`<${Screen} title="Items" sub=${subOf(ctx.tenant?.parts)}>
    <${Tabs} label="Items" value=${tab} onValue=${setTab} tabs=${[{ id: 'items', title: 'Items' }, { id: 'categories', title: 'Categories' }]}>
      ${tab === 'categories' ? html`<${SetupList} key="categories" embedded ...${props} ...${categories} />`
        : html`<${SetupList} key="items" embedded store=${store} ctx=${ctx} type="item" title="Item list" one="an item" sort="Name" size="large" print="item-list" printColumns=${paper} lists=${['itemCategory', 'itemUnit', 'itemTerms', 'taxSetting', 'stockLevel'].filter((t) => store.definition(t))}
          columns=${columns(noVat)} toForm=${itemForm} check=${checkItem} search=${boxBarcodes} fields=${(form, lists, entry, all) => itemFields(form, lists, entry, store, all, noVat)} save=${(change) => saveItem({ store, ctx, run, ...change })}
          more=${({ all, lists }) => isManager(ctx) && html`<${Button} disabled=${!lists} onClick=${() => setLoading({ all, lists })}>Load from a file<//>`} />`}
    <//>
    ${loading && html`<${LoadItems} ...${{ store, ctx, run }} items=${loading.all} lists=${loading.lists} onClose=${() => setLoading(null)} />`}
  <//>`;
}
