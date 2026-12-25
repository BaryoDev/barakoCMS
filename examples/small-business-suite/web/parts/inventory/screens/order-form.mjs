import { html, Button, Columns, DateInput, Form, Loading, MoneyInput, Notice, Panel, QuantityInput, Select, Stack, TextInput, Checkbox, money, qty, sum, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { ItemPicker, NoPlaces, Page, PlaceSelect, above, asOptions, factorOf, holds, inUse, readLists, runNumbered, unitOptions, TheOne } from './common.mjs';
import { lastCosts, readHere } from './data.mjs';
import { dec, listAll } from '../commands/common.mjs';
import { cancelOrder } from '../commands.mjs';
import { ItemDialog } from './item-dialog.mjs';
import { LineList, Narrow, Wide, focusLine, lineTotal, toNextBox } from './lines.mjs';
import { placeOrder } from './together.mjs';

/** A new order. `copy` is an order to start from: { supplier, place, terms, note, boughtFor, lines: [{ item, unit, qty, cost }] }. */
export function NewOrder(props) {
  const { store, navigate, params } = props;
  const read = useLoad(async () => {
    const [lists, bought] = await Promise.all([readLists(store), listAll(store, 'receiptLine')]);
    return { lists, costs: lastCosts(bought) };
  }, [store]);
  return html`<${Page} title="New order" sub="Choose the supplier, then add what you want to buy" more=${html`<${Button} icon="left" onClick=${() => navigate('inventory-orders')}>All orders<//>`}>
    <${Loading} of=${read}>${() => (read.value.lists.places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${OrderForm} ...${props} copy=${params.copy} ...${read.value} />`)}<//>
  <//>`;
}

function startFrom(copy, lists) {
  const lines = copy?.lines ?? [];
  return {
    supplier: copy?.supplier ?? '', place: copy?.place ?? lists.home, terms: copy?.terms === undefined ? '' : String(copy.terms), expected: '', note: copy?.note ?? '', boughtFor: copy?.boughtFor ?? '', lines: lines.map((line) => line.item),
    ...Object.fromEntries(lines.flatMap((line) => [[`unit-${line.item}`, line.unit], [`qty-${line.item}`, String(line.qty)], [`cost-${line.item}`, dec(line.cost).toFixed(2)]])),
  };
}

function OrderForm({ store, ctx, run, navigate, copy, lists, costs }) {
  const [fresh, setFresh] = useState(null);
  const mayApprove = store.can('transition', 'purchaseOrder', 'Approve');
  const { value: here } = useLoad(() => readHere(store, lists.home), [store, lists.home]);
  const form = useForm({
    draft: copy ? `stock-order-${copy.from}` : 'stock-order', initial: { ...startFrom(copy, lists), approve: mayApprove },
    check: (v) => ({
      supplier: !v.supplier && 'Choose the supplier.', lines: v.lines.length === 0 && 'Add at least one item.',
      ...Object.fromEntries(v.lines.flatMap((id) => [[`qty-${id}`, !above(v[`qty-${id}`]) && 'Type how many.'], [`cost-${id}`, !v[`cost-${id}`] && 'Type the cost.']])),
    }),
    submit: async (v) => {
      const lines = v.lines.map((id) => ({ item: id, unit: v[`unit-${id}`], qty: v[`qty-${id}`], unitCost: v[`cost-${id}`] }));
      const approve = v.approve && mayApprove;
      const done = await runNumbered({ run, store }, placeOrder, { supplier: v.supplier, location: v.place, termsDays: v.terms === '' ? undefined : Number(v.terms), expectedOn: v.expected || undefined, note: v.note.trim() || undefined, boughtFor: v.boughtFor.trim() || undefined, lines, approve }, (number, r) => ({
        title: `${TheOne('Order', number)} saved, ${money(r.result.total, { currency: true })}`, detail: approve ? 'It is approved: print it, send it, and receive it here.' : 'It waits for approval by the owner or a supervisor.',
        undoLabel: 'Cancel this order', undo: () => run(cancelOrder, { order: r.result.id, reason: 'Made by mistake.' }, { saved: `${TheOne('Order', number)} is cancelled` }),
      }));
      navigate('inventory-order', { id: done.result.id });
    },
  });
  const v = form.values;
  const items = v.lines.map((id) => lists.items.find((item) => item.id === id)).filter(Boolean);
  const add = (item) => {
    if (!v.lines.includes(item.id)) {
      const cost = costs.get(item.id) ?? item.Cost;
      form.set({ lines: [...v.lines, item.id], [`unit-${item.id}`]: item.Unit, [`qty-${item.id}`]: '', [`cost-${item.id}`]: cost === undefined || cost === null ? '' : dec(cost).toFixed(2) });
    }
    focusLine(item.id);
  };
  const setUnit = (item, unit) => {
    const [from, to] = [factorOf(item, lists.units, v[`unit-${item.id}`]), factorOf(item, lists.units, unit)];
    const cost = costs.get(item.id) ?? item.Cost ?? null;
    form.set({ [`unit-${item.id}`]: unit, ...(cost !== null && from !== to && { [`cost-${item.id}`]: dec(cost).mul(to).toFixed(2) }) });
  };
  const amount = (item) => lineTotal(store, v[`qty-${item.id}`], v[`cost-${item.id}`]);
  const box = (name, item) => ({ ...form.field(`${name}-${item.id}`), hideLabel: true });
  const pickSupplier = (supplier) => form.set({ supplier, terms: String(lists.suppliers.find((s) => s.id === supplier)?.TermsDays ?? '') });
  const columns = [
    { key: 'unit', title: 'Unit', box: true, text: true, width: 160, phone: 'half', render: (item) => (unitOptions(item, lists.units).length > 1 ? html`<${Select} label=${`Unit of ${item.Name}`} options=${unitOptions(item, lists.units)} ...${box('unit', item)} onValue=${(unit) => setUnit(item, unit)} />` : item.Unit) },
    { key: 'qty', title: 'How many', box: true, phone: 'half', render: (item) => html`<${QuantityInput} label=${`How many ${item.Name}`} onEnter=${toNextBox} ...${box('qty', item)} />` },
    { key: 'cost', title: 'Cost each', box: true, width: 160, phone: 'half', render: (item) => html`<${MoneyInput} label=${`Cost of ${item.Name}`} min="0" onEnter=${toNextBox} ...${box('cost', item)} />` },
    { key: 'amount', title: 'Amount', phone: 'half', last: true, render: (item) => money(amount(item)) },
  ];
  return html`<${Wide}><${Form} form=${form} hotkey="F9" submitLabel=${v.approve && mayApprove ? 'Save and approve' : 'Save the order'}><${Stack}>
    <${Narrow}><${Columns} min=${240}><${Select} label="Supplier" required options=${asOptions(inUse(lists.suppliers))} ...${form.field('supplier')} onValue=${pickSupplier} /><${PlaceSelect} label="Deliver to" places=${lists.places} ...${form.field('place')} /><//><//>
    <${Panel} title="Items" action=${html`<strong>${money(sum(items.map(amount)), { currency: true })}</strong>`}><${Stack}>
      <${LineList} title="Items to order" columns=${columns} rows=${items} name=${(item) => item.Name} sub=${(item) => [`${qty(here?.get(item.id)?.qty ?? 0)} ${item.Unit} on hand`, holds(item, lists.units, v[`unit-${item.id}`])].filter(Boolean).join('. ')}
        onRemove=${(item) => form.set({ lines: v.lines.filter((id) => id !== item.id) })} empty=${{ title: 'No items yet', body: 'Find the first one below.' }} />
      ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
      <${Narrow}><${ItemPicker} items=${inUse(lists.items)} units=${lists.units} has=${(item) => `${qty(here?.get(item.id)?.qty ?? 0)} ${item.Unit}`} onPick=${add} onNew=${store.can('create', 'item') && ((name) => setFresh(name))} /><//>
    <//><//>
    <${Narrow}><${Panel} title="Terms"><${Stack}>
      <${Columns} min=${200}><${QuantityInput} label="Days to pay" unit="days" places=${0} ...${form.field('terms')} /><${DateInput} label="Expected on" min=${ctx.businessDate} ...${form.field('expected')} /><//>
      <${TextInput} label="Note for the supplier" multiline ...${form.field('note')} />
      <${TextInput} label="For which project or site" hint="Only a note, and it is printed on the order. The cost of a project is entered in the project." ...${form.field('boughtFor')} />
      ${mayApprove ? html`<${Checkbox} label="Approve it now" hint="An approved order can be received. It is not changed afterwards: cancel it and copy it instead." ...${form.field('approve')} />` : html`<p class="hint">The owner or a supervisor approves it before goods can be received.</p>`}
      <p class="hint">Costs are taken as the supplier writes them, VAT included.</p>
    <//><//><//>
  <//><//>
  ${fresh !== null && html`<${ItemDialog} ...${{ store, ctx, run, name: fresh }} onSaved=${(id, typed) => { form.set({ lines: [...v.lines, id], [`unit-${id}`]: typed.Unit, [`qty-${id}`]: '', [`cost-${id}`]: typed.Cost }); focusLine(id); }} onClose=${() => setFresh(null)} />`}<//>`;
}
