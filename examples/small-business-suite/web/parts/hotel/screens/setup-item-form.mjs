import { html, Stack, Columns, Panel, TextInput, MoneyInput, QuantityInput, Select, Choice, Checkbox, Notice, Button, Row, SearchPicker, matchOptions, dec, useCallback, money, qty } from '../../../shell/kit.mjs';
import { addItem } from '../../inventory/commands.mjs';
import { saveEntry } from './setup-list.mjs';
import { priceNote } from './notes.mjs';
import { earned, markupFrom, number, sameMarkup, taxNow, typedCost, typedMarkup, typedPrice } from './item-price.mjs';

export const ITEM_KINDS = { Goods: 'Goods', Service: 'Service', Material: 'Material' };
const VAT = [{ value: 'Vatable', label: 'With VAT' }, { value: 'Exempt', label: 'Exempt' }, { value: 'ZeroRated', label: 'Zero-rated' }];
const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const shown = (x) => (x === undefined || x === null ? '' : dec(x).toFixed(2));
const plain = (x) => (x === undefined || x === null ? '' : dec(x).toString());
const amount = (x) => number(x)?.toNumber();
const text = (x) => (String(x ?? '').trim() || undefined);
/** Every name once, however it was written, in the order given. */
export const unitNames = (names) => names.map((name) => String(name ?? '').trim()).filter((name, i, all) => name && all.findIndex((other) => same(other, name)) === i);

/** The units to choose from for what was typed. A name nobody uses yet comes first, as a new unit. */
export function unitChoices(names, typed) {
  const text = String(typed ?? '').trim();
  const rows = matchOptions(names.map((name) => ({ id: name, title: name, code: name })), text);
  return !text || names.some((name) => same(name, text)) ? rows : [{ id: text, title: text, code: text, sub: 'Use it as a new unit' }, ...rows];
}

const peso = (x) => money(x, { currency: true });
const percent = (x) => `${qty(number(x))}%`;
const blankUnit = { name: '', factor: '', barcode: '', price: '', use: true };

export function itemForm(r, lists) {
  const terms = lists.itemTerms?.find((t) => t.Item === r?.id);
  return {
    Code: r?.Code ?? '', Barcode: r?.Barcode ?? '', Name: r?.Name ?? '', Category: r?.Category ?? '', Kind: r?.Kind ?? 'Goods', Unit: r?.Unit ?? 'piece', Cost: shown(r?.Cost), Price: shown(r?.Price),
    markup: markupFrom(r?.Cost, r?.Price) ?? '', agreedCost: shown(r?.Cost), isNew: !r, Vat: terms?.Vat ?? 'Vatable', BasicGoods: Boolean(terms?.BasicGoods), DiscountEligible: Boolean(r?.DiscountEligible), TrackStock: r ? Boolean(r.TrackStock) : true, ReorderLevel: plain(r?.ReorderLevel), use: !r?.Inactive,
    units: (lists.itemUnit ?? []).filter((u) => u.Item === r?.id && r).map((u) => ({ id: u.id, name: u.Name, factor: plain(u.Factor), barcode: u.Barcode ?? '', price: shown(u.Price), agreedCost: shown(r?.Cost), use: !u.Inactive })),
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
    const was = before.find((u) => u.id === unit.id);
    if (was && JSON.stringify(unitData(unit)) === JSON.stringify(unitData(was))) continue;
    await saveEntry(store, ctx, 'itemUnit', unit.id ? await store.get(unit.id) : null, unitData(unit, entry.id));
  }
  return entry;
}

/** Said when the cost is another one than the price was set for. The price stays until somebody takes the other one. */
const KeptPrice = ({ other, price, markup, onUse, what = 'price' }) => other && html`<${Notice} tone="wait" live title=${`The ${what} stays ${peso(number(price))}`} action=${html`<${Button} onClick=${onUse}>Use ${peso(other.price)}<//>`}>With the new cost that is a mark-up of ${percent(markup)}. The mark-up was ${percent(other.markup)} before; keeping it gives ${peso(other.price)}.<//>`;

/** Said under the cost, because a cost with VAT and one without look the same. */
function costHint(tax, { Vat, Kind, TrackStock }, chargesVat) {
  if (!tax?.VatRegistered || Vat !== 'Vatable' || Kind === 'Service' || !TrackStock) return 'What you pay for one.';
  return chargesVat ? 'What you pay for one, with the VAT in it.' : 'What you pay for one. The supplier charges no VAT.';
}

function Prices({ form, tax, chargesVat }) {
  const v = form.values;
  const e = earned({ cost: v.Cost, price: v.Price, vat: v.Vat, chargesVat }, tax);
  const other = sameMarkup({ agreedCost: v.agreedCost, cost: v.Cost, price: v.Price });
  return html`<${Columns} min=${170}>
      <${MoneyInput} label="Cost" min="0" hint=${costHint(tax, v, chargesVat)} ...${form.field('Cost')} onValue=${(cost) => form.set(typedCost(v, cost))} /><${QuantityInput} label="Mark-up" unit="%" places=${2} ...${form.field('markup')} onValue=${(markup) => form.set(typedMarkup(v, markup))} />
      <${MoneyInput} label="Price" min="0" ...${form.field('Price')} onValue=${(price) => form.set(typedPrice(v, price))} /><//>
    <${KeptPrice} other=${other} price=${v.Price} markup=${v.markup} onUse=${() => form.set(typedPrice(v, other.price))} />
    <p class="hint">${e.amount === null ? 'Type a cost and a mark-up to work out the price, or type the price.' : `Each ${v.Unit || 'one'} earns ${money(e.amount, { currency: true })} ${tax?.VatRegistered ? 'after VAT, ' : 'or '}${e.percent}% of the price${tax?.VatRegistered ? ' without VAT' : ''}.`}</p>`;
}

const costOfUnit = (cost, factor) => { const [c, f] = [number(cost), number(factor)]; return c && !c.isZero() && f && f.cmp(0) > 0 ? c.mul(f).round(4) : null; };

/** What one of a larger unit costs and earns, from the cost of the smallest unit. */
function UnitMoney({ unit, v, tax, chargesVat, name, onUse }) {
  const cost = costOfUnit(v.Cost, unit.factor);
  if (!cost) return null;
  const e = earned({ cost: cost.toString(), price: unit.price, vat: v.Vat, chargesVat }, tax);
  const other = sameMarkup({ agreedCost: costOfUnit(unit.agreedCost, unit.factor)?.toString(), cost: cost.toString(), price: unit.price });
  return html`<p class="hint">One ${name} costs ${peso(cost)}, for ${qty(number(unit.factor))} ${v.Unit}. ${e.markup === null ? 'It has no price of its own.' : `The mark-up is ${percent(e.markup)}, and each earns ${peso(e.amount)}${tax?.VatRegistered ? ' after VAT' : ''}.`}</p>
    <${KeptPrice} other=${other} price=${unit.price} markup=${e.markup} what=${`price of one ${name}`} onUse=${() => onUse(other.price)} />`;
}

function Units({ form, tax, chargesVat }) {
  const units = form.values.units;
  const set = (i, patch) => form.set({ units: units.map((u, n) => (n === i ? { ...u, ...patch } : u)) });
  const { Unit } = form.values;
  return html`<${Panel} title="Other units"><${Stack}>
    ${units.length === 0 && html`<p class="hint">If you also sell or buy it by the box or dozen, add that unit here. Stock is always counted in ${Unit || 'the smallest unit'}.</p>`}
    ${units.map((u, i) => html`<${Stack} tight key=${u.id ?? `new${i}`}><${Columns} min=${150}>
      <${TextInput} label=${`Unit ${i + 1}`} placeholder="box" value=${u.name} onValue=${(name) => set(i, { name })} /><${QuantityInput} label=${`Unit ${i + 1} contains`} unit=${Unit} value=${u.factor} onValue=${(factor) => set(i, { factor })} />
      <${MoneyInput} label=${`Unit ${i + 1} price`} min="0" value=${u.price} onValue=${(price) => set(i, { price, agreedCost: form.values.Cost })} /><${TextInput} label=${`Unit ${i + 1} barcode`} value=${u.barcode} onValue=${(barcode) => set(i, { barcode })} /><//>
      <${UnitMoney} unit=${u} v=${form.values} tax=${tax} chargesVat=${chargesVat} name=${u.name.trim() || `Unit ${i + 1}`} onUse=${(price) => set(i, { price, agreedCost: form.values.Cost })} />
      <${Row}>${u.id ? html`<${Checkbox} label=${`Unit ${i + 1} is in use`} value=${u.use} onValue=${(use) => set(i, { use })} />` : html`<${Button} quiet icon="trash" onClick=${() => form.set({ units: units.filter((_, n) => n !== i) })}>Take off unit ${i + 1}<//>`}<//><//>`)}
    ${form.errors.units && html`<${Notice} tone="bad" live title=${form.errors.units} />`}
    <${Row}><${Button} icon="plus" onClick=${() => form.set({ units: [...units, blankUnit] })}>Add a unit<//><//>
  <//><//>`;
}

/** What was typed is always the first choice, so Enter never takes a longer name for it. Leaving the box keeps it too. */
function UnitPicker({ form, inUse }) {
  const names = unitNames([...inUse, form.values.Unit]);
  const known = names.join('|');
  const find = useCallback((typed) => unitChoices(names, typed), [known]);
  const leave = (event) => { const typed = event.target.value.trim(); if (typed) form.set({ Unit: names.find((name) => same(name, typed)) ?? typed }); };
  return html`<div onBlurCapture=${leave}><${SearchPicker} label="Smallest unit" required placeholder="Choose one, or type a new one" ...${form.field('Unit')} options=${names.map((n) => ({ id: n, title: n }))} find=${find} /></div>`;
}

/** `noVat` holds the items whose cost has no VAT in it. */
export function itemFields(form, lists, entry, store, all = [], noVat = undefined) {
  const tax = taxNow(lists.taxSetting);
  const goods = form.values.Kind !== 'Service';
  const isStocked = goods && form.values.TrackStock;
  const chargesVat = isStocked && !noVat?.has(entry?.id);
  return html`
    <${Columns} min=${220}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Code" required ...${form.field('Code')} /><${TextInput} label="Barcode" hint="Click here and scan it." ...${form.field('Barcode')} />
      <${Select} label="Category" placeholder="No category" options=${lists.itemCategory.map((c) => ({ value: c.id, label: c.Name }))} ...${form.field('Category')} /><//>
    <${Columns} min=${220}><${Choice} label="Kind" options=${Object.entries(ITEM_KINDS).map(([value, label]) => ({ value, label }))} ...${form.field('Kind')} />
      <${UnitPicker} form=${form} inUse=${['piece', 'kilo', 'bottle', 'box', ...all.map((item) => item.Unit), ...(lists.itemUnit ?? []).map((u) => u.Name)]} /><//>
    <${Prices} form=${form} tax=${tax} chargesVat=${chargesVat} />
    <${Columns} min=${260}>${store.definition('itemTerms') && html`<${Choice} label="VAT" options=${VAT} ...${form.field('Vat')} />`}
      <${Stack} tight><${Checkbox} label="Senior and PWD discount allowed" ...${form.field('DiscountEligible')} />${store.definition('itemTerms') && html`<${Checkbox} label="Basic goods, for the 5 percent discount" ...${form.field('BasicGoods')} />`}<//><//>
    ${goods && html`<${Columns} min=${260}><${Checkbox} label="Keep stock of this item" hint="Opening stock is entered under Stock, as a count, at the cost written here." ...${form.field('TrackStock')} />${form.values.TrackStock && html`<${QuantityInput} label="Say it is low at" unit=${form.values.Unit} ...${form.field('ReorderLevel')} />`}<//>`}
    ${store.definition('itemUnit') && goods && html`<${Units} form=${form} tax=${tax} chargesVat=${chargesVat} />`}
    ${entry && html`<${Checkbox} label="This item is in use" hint="An item not in use cannot be sold. Past sales stay." ...${form.field('use')} />`}`;
}
