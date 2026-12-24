import { html, Stack, Columns, Panel, TextInput, MoneyInput, QuantityInput, Select, Choice, Checkbox, Notice, Button, Row, SearchPicker, dec, useState, money } from '../../../shell/kit.mjs';
import { addItem } from '../../inventory/commands.mjs';
import { saveEntry } from './setup-list.mjs';
import { priceNote } from './notes.mjs';
import { earned, markupFrom, number, priceFrom, taxNow } from './item-price.mjs';

export const ITEM_KINDS = { Goods: 'Goods', Service: 'Service', Material: 'Material' };
const VAT = [{ value: 'Vatable', label: 'With VAT' }, { value: 'Exempt', label: 'Exempt' }, { value: 'ZeroRated', label: 'Zero-rated' }];
const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const shown = (x) => (x === undefined || x === null ? '' : dec(x).toFixed(2));
const plain = (x) => (x === undefined || x === null ? '' : dec(x).toString());
const amount = (x) => number(x)?.toNumber();
const text = (x) => (String(x ?? '').trim() || undefined);
const blankUnit = { name: '', factor: '', barcode: '', price: '', use: true };

export function itemForm(r, lists) {
  const terms = lists.itemTerms?.find((t) => t.Item === r?.id);
  return {
    Code: r?.Code ?? '', Barcode: r?.Barcode ?? '', Name: r?.Name ?? '', Category: r?.Category ?? '', Kind: r?.Kind ?? 'Goods', Unit: r?.Unit ?? 'piece', Cost: shown(r?.Cost), Price: shown(r?.Price),
    markup: markupFrom(r?.Cost, r?.Price) ?? '', Vat: terms?.Vat ?? 'Vatable', BasicGoods: Boolean(terms?.BasicGoods), DiscountEligible: Boolean(r?.DiscountEligible), TrackStock: r ? Boolean(r.TrackStock) : true, ReorderLevel: plain(r?.ReorderLevel), use: !r?.Inactive,
    units: (lists.itemUnit ?? []).filter((u) => u.Item === r?.id && r).map((u) => ({ id: u.id, name: u.Name, factor: plain(u.Factor), barcode: u.Barcode ?? '', price: shown(u.Price), use: !u.Inactive })),
  };
}

export function checkItem(v, { all, lists }) {
  const other = v.Barcode && [...all, ...(lists.itemUnit ?? []).filter((u) => !v.units.some((mine) => mine.id === u.id))].find((r) => same(r.Barcode, v.Barcode));
  const bad = v.units.findIndex((u) => !u.name.trim() || !(number(u.factor)?.cmp(0) > 0));
  const twice = v.units.some((u, i) => same(u.name, v.Unit) || v.units.some((x, j) => j < i && same(x.name, u.name)));
  return {
    Code: all.some((r) => same(r.Code, v.Code)) && 'Another item has this code.',
    Barcode: other && `${other.Name} has this barcode already.`,
    units: bad >= 0 ? `Other unit ${bad + 1} needs a name, and how much it contains.` : twice && 'Two units have the same name.',
  };
}

const data = (v) => ({
  Code: v.Code.trim(), Barcode: text(v.Barcode), Name: v.Name.trim(), Category: v.Category, Kind: v.Kind, Unit: v.Unit.trim(), Cost: amount(v.Cost), Price: amount(v.Price),
  DiscountEligible: v.DiscountEligible, TrackStock: v.Kind !== 'Service' && v.TrackStock, ReorderLevel: v.Kind === 'Service' ? undefined : amount(v.ReorderLevel), Inactive: !v.use,
});
const unitData = (u, item) => ({ Item: item, Name: u.name.trim(), Factor: amount(u.factor), Barcode: text(u.barcode), Price: amount(u.price), Inactive: !u.use });

/** A new item is saved whole or not at all. A change goes entry by entry, the item itself first. */
export async function saveItem({ store, ctx, run, entry, values: v, lists }) {
  const item = data(v);
  if (!entry) {
    const units = v.units.map((u) => ({ name: u.name.trim(), factor: amount(u.factor), price: amount(u.price), barcode: text(u.barcode) }));
    return run(addItem, { code: item.Code, barcode: item.Barcode, name: item.Name, category: item.Category || undefined, kind: item.Kind, unit: item.Unit, price: item.Price, cost: item.Cost, trackStock: item.TrackStock, reorderLevel: item.ReorderLevel, discountEligible: item.DiscountEligible, vat: v.Vat, basicGoods: v.BasicGoods, units });
  }
  await saveEntry(store, ctx, 'item', entry, item);
  await priceNote(store, ctx, { subject: `${item.Code} ${item.Name}`, id: entry.id, from: entry.data.Price, to: item.Price });
  const terms = lists.itemTerms?.find((t) => t.Item === entry.id);
  if (v.Vat !== (terms?.Vat ?? 'Vatable') || v.BasicGoods !== Boolean(terms?.BasicGoods)) {
    await saveEntry(store, ctx, 'itemTerms', terms ? await store.get(terms.id) : null, { Item: entry.id, Vat: v.Vat, BasicGoods: v.BasicGoods });
  }
  const before = itemForm({ ...entry.data, id: entry.id }, lists).units;
  for (const unit of v.units) {
    if (JSON.stringify(unit) === JSON.stringify(before.find((u) => u.id === unit.id))) continue;
    await saveEntry(store, ctx, 'itemUnit', unit.id ? await store.get(unit.id) : null, unitData(unit, entry.id));
  }
  return entry;
}

function Prices({ form, tax }) {
  const v = form.values;
  const e = earned({ cost: v.Cost, price: v.Price, vat: v.Vat }, tax);
  const setCost = (Cost) => form.set({ Cost, ...(v.markup !== '' && priceFrom(Cost, v.markup) ? { Price: priceFrom(Cost, v.markup) } : { markup: markupFrom(Cost, v.Price) ?? '' }) });
  const setMarkup = (markup) => form.set({ markup, ...(priceFrom(v.Cost, markup) ? { Price: priceFrom(v.Cost, markup) } : {}) });
  const setPrice = (Price) => form.set({ Price, markup: markupFrom(v.Cost, Price) ?? '' });
  return html`<${Columns} min=${170}>
      <${MoneyInput} label="Cost" min="0" ...${form.field('Cost')} onValue=${setCost} /><${QuantityInput} label="Mark-up" unit="%" places=${2} ...${form.field('markup')} onValue=${setMarkup} />
      <${MoneyInput} label="Price" min="0" ...${form.field('Price')} onValue=${setPrice} /><//>
    <p class="hint">${e.amount === null ? 'Type a cost and a mark-up to work out the price, or type the price.' : `Each ${v.Unit || 'one'} earns ${money(e.amount, { currency: true })} ${tax?.VatRegistered ? 'after VAT, ' : 'or '}${e.percent}% of the price${tax?.VatRegistered ? ' without VAT' : ''}.`}</p>`;
}

function Units({ form }) {
  const units = form.values.units;
  const set = (i, patch) => form.set({ units: units.map((u, n) => (n === i ? { ...u, ...patch } : u)) });
  const { Unit } = form.values;
  return html`<${Panel} title="Other units"><${Stack}>
    ${units.length === 0 && html`<p class="hint">If you also sell or buy it by the box or dozen, add that unit here. Stock is always counted in ${Unit || 'the smallest unit'}.</p>`}
    ${units.map((u, i) => html`<${Stack} tight key=${u.id ?? `new${i}`}><${Columns} min=${150}>
      <${TextInput} label=${`Unit ${i + 1}`} placeholder="box" value=${u.name} onValue=${(name) => set(i, { name })} /><${QuantityInput} label=${`Unit ${i + 1} contains`} unit=${Unit} value=${u.factor} onValue=${(factor) => set(i, { factor })} />
      <${MoneyInput} label=${`Unit ${i + 1} price`} min="0" value=${u.price} onValue=${(price) => set(i, { price })} /><${TextInput} label=${`Unit ${i + 1} barcode`} value=${u.barcode} onValue=${(barcode) => set(i, { barcode })} /><//>
      <${Row}>${u.id ? html`<${Checkbox} label=${`Unit ${i + 1} is in use`} value=${u.use} onValue=${(use) => set(i, { use })} />` : html`<${Button} quiet icon="trash" onClick=${() => form.set({ units: units.filter((_, n) => n !== i) })}>Take off unit ${i + 1}<//>`}<//><//>`)}
    ${form.errors.units && html`<${Notice} tone="bad" live title=${form.errors.units} />`}
    <${Row}><${Button} icon="plus" onClick=${() => form.set({ units: [...units, blankUnit] })}>Add a unit<//><//>
  <//><//>`;
}

function UnitPicker({ form, inUse }) {
  const [fresh, setFresh] = useState('');
  const names = [...new Set([...inUse, fresh, form.values.Unit].filter(Boolean))];
  return html`<${SearchPicker} label="Smallest unit" required ...${form.field('Unit')} options=${names.map((n) => ({ id: n, title: n }))} create=${{ label: 'Use a new unit', onCreate: (t) => { setFresh(t.trim()); form.set({ Unit: t.trim() }); } }} />`;
}

export function itemFields(form, lists, entry, store) {
  const goods = form.values.Kind !== 'Service';
  return html`
    <${Columns} min=${220}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Code" required ...${form.field('Code')} /><${TextInput} label="Barcode" hint="Click here and scan it." ...${form.field('Barcode')} />
      <${Select} label="Category" placeholder="No category" options=${lists.itemCategory.map((c) => ({ value: c.id, label: c.Name }))} ...${form.field('Category')} /><//>
    <${Columns} min=${220}><${Choice} label="Kind" options=${Object.entries(ITEM_KINDS).map(([value, label]) => ({ value, label }))} ...${form.field('Kind')} />
      <${UnitPicker} form=${form} inUse=${['piece', 'kilo', 'bottle', 'box', ...(lists.itemUnit ?? []).map((u) => u.Name)]} /><//>
    <${Prices} form=${form} tax=${taxNow(lists.taxSetting)} />
    <${Columns} min=${260}>${store.definition('itemTerms') && html`<${Choice} label="VAT" options=${VAT} ...${form.field('Vat')} />`}
      <${Stack} tight><${Checkbox} label="Senior and PWD discount allowed" ...${form.field('DiscountEligible')} />${store.definition('itemTerms') && html`<${Checkbox} label="Basic goods, for the 5 percent discount" ...${form.field('BasicGoods')} />`}<//><//>
    ${goods && html`<${Columns} min=${260}><${Checkbox} label="Keep stock of this item" hint="Opening stock is entered under Stock, as a count." ...${form.field('TrackStock')} />${form.values.TrackStock && html`<${QuantityInput} label="Say it is low at" unit=${form.values.Unit} ...${form.field('ReorderLevel')} />`}<//>`}
    ${store.definition('itemUnit') && goods && html`<${Units} form=${form} />`}
    ${entry && html`<${Checkbox} label="This item is in use" hint="An item not in use cannot be sold. Past sales stay." ...${form.field('use')} />`}`;
}
