import { html, Button, Checkbox, Empty, Form, Loading, MoneyInput, Notice, Panel, QuantityInput, Select, SheetRows, SheetTable, Stack, CsvExport, dec, money, qty, sum, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { ItemPicker, NoPlaces, Page, PlaceSelect, above, asOptions, inUse, linesText, nameIn, plural } from './common.mjs';
import { readReorder } from './data.mjs';
import { LineList, Narrow, Wide, focusLine, lineTotal, toNextBox } from './lines.mjs';
import { placeOrder } from './together.mjs';

const paper = [{ key: 'supplierName', title: 'Supplier' }, { key: 'code', title: 'Code', nowrap: true }, { key: 'name', title: 'Item' }, { key: 'unit', title: 'Unit' }, { key: 'qty', title: 'On hand', type: 'qty' }, { key: 'onOrder', title: 'On order', type: 'qty' }, { key: 'reorderLevel', title: 'Low at', type: 'qty' }, { key: 'order', title: 'To order', type: 'qty' }, { key: 'cost', title: 'Cost each', type: 'money' }];

export function Reorder({ store, ctx, run, navigate }) {
  const read = useLoad(() => readReorder(store), [store]);
  return html`<${Loading} of=${read}>${() => (read.value.lists.places.length === 0 ? html`<${Page} title="What to buy"><${NoPlaces} navigate=${navigate} /><//>` : html`<${ReorderForm} ...${{ store, ctx, run, navigate }} ...${read.value} />`)}<//>`;
}

function ReorderForm({ store, ctx, run, navigate, rows, lists, costs, lastSupplier, waiting, capped }) {
  const [printing, setPrinting] = useState(false);
  const mayApprove = store.can('transition', 'purchaseOrder', 'Approve');
  const added = (extra) => extra.filter((id) => !rows.some((r) => r.item === id)).map((id) => lists.items.find((i) => i.id === id)).filter(Boolean)
    .map((item) => ({ id: item.id, item: item.id, code: item.Code, name: item.Name, unit: item.Unit, reorderLevel: item.ReorderLevel ?? null, qty: null, onOrder: null, suggested: '', supplier: lastSupplier.get(item.id) ?? null, lastCost: costs.get(item.id) ?? item.Cost ?? null, draft: waiting.get(item.id) ?? '', extra: true }));
  const linesOf = (v) => [...rows, ...added(v.extra)].map((row) => ({
    ...row, tick: v[`tick-${row.id}`] ?? !row.draft, order: v[`qty-${row.id}`] ?? String(row.suggested), cost: v[`cost-${row.id}`] ?? (row.lastCost === null ? '' : dec(row.lastCost).toFixed(2)), supplier: v[`from-${row.id}`] ?? row.supplier ?? '',
  }));
  const chosenOf = (v) => linesOf(v).filter((line) => line.tick);
  const form = useForm({
    draft: 'stock-reorder', initial: { place: lists.home, extra: [], approve: mayApprove },
    check: (v) => {
      const chosen = chosenOf(v);
      const each = chosen.flatMap((line) => [[`qty-${line.id}`, !above(line.order) && 'Type how many.'], [`cost-${line.id}`, line.cost === '' && 'Type the cost.'], [`from-${line.id}`, !line.supplier && 'Choose who sells it.']]);
      return { ...Object.fromEntries(each), lines: chosen.length === 0 && 'Tick at least one item to order.' };
    },
    submit: async (v) => {
      const chosen = chosenOf(v);
      const approve = v.approve && mayApprove;
      const suppliers = [...new Set(chosen.map((line) => line.supplier))];
      let made;
      for (const [index, supplier] of suppliers.entries()) {
        const lines = chosen.filter((line) => line.supplier === supplier).map((line) => ({ item: line.item, qty: line.order, unitCost: line.cost }));
        const last = index === suppliers.length - 1;
        made = await run(placeOrder, { supplier, location: v.place, lines, approve }, { saved: () => last && {
          title: `${plural(suppliers.length, 'order')} made for ${linesText(chosen.length)}`,
          detail: approve ? 'Open it to print and send it. A wrong one can be cancelled until something is received.' : 'Not sent yet: the owner or a supervisor approves first. A wrong one can be cancelled.',
        } });
      }
      if (suppliers.length === 1) navigate('inventory-order', { id: made.result.id });
      else navigate('inventory-orders', {}, { fresh: true });
    },
  });
  const lines = linesOf(form.values);
  const chosen = lines.filter((line) => line.tick);
  const groups = [...new Set(lines.map((line) => line.supplier))].sort((a, b) => (a === '' ? -1 : b === '' ? 1 : nameIn(lists.suppliers, a).localeCompare(nameIn(lists.suppliers, b))));
  const orders = new Set(chosen.map((line) => line.supplier)).size;
  const totalOf = (list) => sum(list.map((line) => lineTotal(store, line.order, line.cost)));
  const add = (item) => { if (!lines.some((line) => line.id === item.id)) form.set({ extra: [...form.values.extra, item.id] }); focusLine(item.id); };
  const file = lines.map((line) => ({ ...line, supplierName: nameIn(lists.suppliers, line.supplier) }));
  return html`<${Page} title="What to buy" sub="Items at or under the number you call low, less what is already on order"
    more=${html`<${Button} icon="print" disabled=${lines.length === 0} onClick=${() => setPrinting(true)}>Print<//><${CsvExport} name=${`reorder-list-${ctx.businessDate}`} columns=${paper} rows=${file} capped=${capped} />`}>
    ${capped && html`<${Notice} tone="wait" title="Not everything could be read">There are too many entries. Check an item before you order it.<//>`}
    <${Wide}><${Form} form=${form} hotkey="F9" submitLabel=${orders === 0 ? 'Make the orders' : `Make ${plural(orders, 'order')}, ${money(totalOf(chosen), { currency: true })}`}><${Stack}>
      ${lines.length === 0 && html`<${Empty} title="Nothing needs to be bought" body="Every item is above the number you call low, or already on order. You can still add one below." />`}
      ${groups.map((supplier) => {
        const own = lines.filter((line) => line.supplier === supplier);
        return html`<${Panel} key=${supplier} title=${supplier ? nameIn(lists.suppliers, supplier) : 'Never bought yet: choose who sells it'} action=${html`<strong>${money(totalOf(own.filter((line) => line.tick)), { currency: true })}</strong>`}>
          <${LineList} title=${`To order from ${nameIn(lists.suppliers, supplier) || 'a new supplier'}`} rows=${own} name=${(line) => line.name} sub=${(line) => [line.code, line.draft && `already on order ${line.draft}, not approved yet`].filter(Boolean).join(', ')} columns=${lineColumns(form, lists)} />
        <//>`;
      })}
      ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
      <${Narrow}><${Panel} title="The orders"><${Stack}>
        <${ItemPicker} label="Add another item" items=${inUse(lists.items).filter((i) => i.TrackStock)} units=${lists.units} onPick=${add} />
        <${PlaceSelect} label="Deliver to" places=${lists.places} ...${form.field('place')} />
        ${mayApprove ? html`<${Checkbox} label="Approve them now" hint="An approved order can be sent and received." ...${form.field('approve')} />` : html`<p class="hint">The owner or a supervisor approves the orders before goods can be received.</p>`}
      <//><//><//>
    <//><//><//>
    ${printing && html`<${ReportPrint} name="reorder-list" store=${store} ctx=${ctx} title="What to buy" onClose=${() => setPrinting(false)}>${() => html`<${SheetTable} columns=${paper} rows=${file} /><${SheetRows} rows=${[['At last cost', money(totalOf(lines)), 'strong']]} />`}<//>`}
  <//>`;
}
const lineColumns = (form, lists) => {
  const now = form.field;
  const box = (name, line, value) => ({ ...now(`${name}-${line.id}`), value, hideLabel: true, disabled: !line.tick });
  return [
    { key: 'tick', title: 'Order', box: true, width: 110, text: true, render: (line) => html`<${Checkbox} label=${html`<span class="unseen">Order ${line.name}</span>`} value=${line.tick} onValue=${(tick) => form.set({ [`tick-${line.id}`]: tick })} />` },
    { key: 'qty', title: 'On hand', render: (line) => (line.qty === null ? '' : `${qty(line.qty)} ${line.unit}`) }, { key: 'reorderLevel', title: 'Low at', render: (line) => qty(line.reorderLevel) },
    { key: 'order', title: 'How many', box: true, width: 150, phone: 'half', render: (line) => html`<${QuantityInput} label=${`How many ${line.name}`} unit=${line.unit} onEnter=${toNextBox} ...${box('qty', line, line.order)} />` },
    { key: 'cost', title: 'Cost each', box: true, width: 150, phone: 'half', render: (line) => html`<${MoneyInput} label=${`Cost of ${line.name}`} min="0" onEnter=${toNextBox} ...${box('cost', line, line.cost)} />` },
    { key: 'from', title: 'Buy from', box: true, width: 210, text: true, phone: 'full', render: (line) => html`<${Select} label=${`Who sells ${line.name}`} options=${asOptions(inUse(lists.suppliers))} ...${box('from', line, line.supplier)} />` },
  ];
};
