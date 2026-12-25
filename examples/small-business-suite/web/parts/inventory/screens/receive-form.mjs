import { html, Button, Checkbox, Choice, Columns, DateInput, Form, MoneyInput, Notice, Panel, QuantityInput, Row, Select, Stack, TextInput, addDays, checkQuantity, dec, money, qty, showDate, sum, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { receiveDelivery } from '../commands.mjs';
import { isBlank, taxOn } from '../commands/common.mjs';
import { vatFor } from '../commands/purchases.mjs';
import { withoutVat } from '../../shared/item-cost.mjs';
import { ItemPicker, PlaceSelect, above, asOptions, factorOf, holds, inUse, runNumbered, unitOptions, TheOne } from './common.mjs';
import { LineList, Narrow, Wide, focusLine, lineTotal, toNextBox } from './lines.mjs';
import { ItemDialog } from './item-dialog.mjs';

const read = (text) => (isBlank(text) || checkQuantity(text) ? dec(0) : dec(text));
const cost2 = (cost) => (isBlank(cost) ? '' : dec(cost).toFixed(2));

const nowOf = (v, row) => v[`now-${row.key}`] ?? (row.free || row.again ? '' : String(row.left));

const itemLines = (order, extra, lists) => [
  ...(order?.lines ?? []).map((line) => ({ key: line.id, line, item: line.item, name: line.name, unit: line.Unit, ordered: line.Qty, before: line.received, left: line.left, cost: line.UnitCost })),
  ...extra.map((id) => lists.items.find((item) => item.id === id)).filter(Boolean).map((item) => ({ key: item.id, item, name: item.Name, unit: item.Unit, free: true })),
];

/** One line for each line of the order, then whatever else came. Goods that came in more than one lot have a line for each lot, and what is still to come goes down from line to line. */
export const linesOf = (order, v, lists) => itemLines(order, v.extra, lists).flatMap((first) => {
  const rows = [first];
  for (const { key, of } of v.again ?? []) {
    const before = rows.at(-1);
    if (of === first.key) rows.push({ ...first, key, of, again: true, name: `${first.name}, lot ${rows.length + 1}`, ...(!first.free && { left: dec(before.left).sub(read(nowOf(v, before))).max(0).toNumber() }) });
  }
  return rows;
});

/** How a delivery is written down: what came of each line, next to what was ordered, what came before and what is still to come. */
export function ReceiveForm({ store, ctx, run, navigate, order, lists }) {
  const [fresh, setFresh] = useState(null);
  const me = useLoad(() => staffOf(store, ctx), [store, ctx.user.id]);
  const registered = useLoad(async () => Boolean((await taxOn(store, ctx.businessDate)).VatRegistered), [store, ctx.businessDate]);
  const vat = useLoad(async () => vatFor(store, await taxOn(store, ctx.businessDate), { ChargesVat: true }, new Map(lists.items.map((item) => [item.id, item]))), [store, ctx.businessDate, lists.items]);
  const isAdded = (v) => Boolean(lists.suppliers.find((s) => s.id === v.supplier)?.ChargesVat && registered.value && v.vat === 'no');
  // The cost on an order and on an item has the VAT in it, and their paper may not.
  const usualCost = (v, row) => {
    const cost = row.free ? (isBlank(row.item.Cost) ? '' : dec(row.item.Cost).mul(factorOf(row.item, lists.units, v[`unit-${row.key}`] ?? row.unit))) : row.cost;
    return isBlank(cost) ? '' : cost2(withoutVat(cost, (isAdded(v) && vat.value?.[row.item.id]) || 0));
  };
  const costFor = (v, row) => {
    const sameUnit = row.again && v[`unit-${row.key}`] === v[`unit-${row.of}`];
    return v[`cost-${row.key}`] ?? (sameUnit ? v[`cost-${row.of}`] : undefined) ?? usualCost(v, row);
  };
  const overBy = (v, row) => (row.free ? dec(0) : read(nowOf(v, row)).sub(row.left));
  const amountOf = (v, row, vatOnTop) => lineTotal(store, nowOf(v, row), costFor(v, row), v.cheaper ? v[`off-${row.key}`] : '', vatOnTop);
  const atNoCost = (v, row) => above(read(nowOf(v, row))) && amountOf(v, row) !== '' && dec(amountOf(v, row)).isZero();
  const form = useForm({
    draft: `stock-receive-${order?.id ?? 'free'}`,
    initial: { supplier: order?.Supplier ?? '', place: order?.Location ?? lists.home, extra: [], invoice: '', terms: order ? String(order.TermsDays ?? 0) : '', vat: 'yes', by: '', note: '', cheaper: false, lots: false, again: [] },
    check: (v) => {
      const rows = linesOf(order, v, lists);
      const came = rows.filter((row) => above(read(nowOf(v, row))));
      return {
        supplier: !v.supplier && 'Choose the supplier.', lines: came.length === 0 && 'Type how many came of at least one item.',
        ...Object.fromEntries(came.flatMap((row) => [[`cost-${row.key}`, !costFor(v, row) ? 'Type the cost.' : atNoCost(v, row) && !v[`gift-${row.key}`] && 'Type the cost, or tick that it came free.'], [`why-${row.key}`, overBy(v, row).cmp(0) > 0 && !v[`why-${row.key}`]?.trim() && 'Say why more is accepted.']])),
      };
    },
    submit: async (v) => {
      const lines = linesOf(order, v, lists).filter((row) => above(read(nowOf(v, row)))).map((row) => ({
        ...(row.free ? { item: row.item.id, unit: v[`unit-${row.key}`] } : { orderLine: row.line.id }), qty: nowOf(v, row), unitCost: costFor(v, row), amountOff: (v.cheaper && v[`off-${row.key}`]) || undefined, overReason: overBy(v, row).cmp(0) > 0 ? v[`why-${row.key}`].trim() : undefined, free: Boolean(v[`gift-${row.key}`]),
        ...(v.lots && { lot: v[`lot-${row.key}`], expiresOn: v[`expires-${row.key}`] }),
      }));
      const supplier = lists.suppliers.find((s) => s.id === v.supplier);
      const input = { order: order?.id, supplier: v.supplier, location: v.place, supplierInvoice: v.invoice.trim() || undefined, termsDays: v.terms === '' ? undefined : Number(v.terms), receivedBy: v.by || me.value?.id, note: v.note.trim() || undefined, includesVat: registered.value === false || v.vat === 'yes', lines };
      await runNumbered({ run, store }, receiveDelivery, input, (number, r) => ({
        title: `${TheOne('Delivery', number)} saved, ${money(r.result.total, { currency: true })} owed to ${supplier.Name}`,
        detail: `Stock is up. ${order ? (r.result.orderComplete ? 'The order is complete.' : 'The rest is still to come.') : ''} If a line is wrong, open the delivery and take that line back.`.replace('  ', ' '),
        openLabel: 'Open the delivery', open: () => navigate('inventory-receipt', { id: r.result.id }),
      }));
      navigate(order ? 'inventory-order' : 'inventory-receipts', order ? { id: order.id } : {});
    },
  });
  const v = form.values;
  const rows = linesOf(order, v, lists);
  const supplier = lists.suppliers.find((s) => s.id === v.supplier);
  const amount = (row) => amountOf(v, row);
  const isOnTop = isAdded(v);
  const net = sum(rows.map(amount));
  const bill = isOnTop && vat.value ? sum(rows.map((row) => amountOf(v, row, vat.value[row.item.id]))) : net;
  const all = (value) => form.set(Object.fromEntries(rows.filter((row) => !row.free).map((row) => [`now-${row.key}`, value(row)])));
  const add = (item) => {
    if (!v.extra.includes(item.id)) form.set({ extra: [...v.extra, item.id], [`unit-${item.id}`]: item.Unit, [`now-${item.id}`]: '', [`cost-${item.id}`]: undefined });
    focusLine(item.id);
  };
  const addLot = (row) => {
    const of = row.of ?? row.key;
    const key = `${of}#${1 + Math.max(1, ...v.again.map((line) => Number(line.key.split('#')[1])))}`;
    form.set({ again: [...v.again, { key, of }], [`unit-${key}`]: v[`unit-${row.key}`] });
    focusLine(key);
  };
  const takeOff = (row) => {
    if (row.again) form.set({ again: v.again.filter((line) => line.key !== row.key) });
    else if (row.free) form.set({ extra: v.extra.filter((id) => id !== row.key), again: v.again.filter((line) => line.of !== row.key) });
    else form.set({ [`now-${row.key}`]: '' });
  };
  const setUnit = (row, unit) => form.set({ [`unit-${row.key}`]: unit, ...(!isBlank(row.item.Cost) && { [`cost-${row.key}`]: undefined }) });
  const due = supplier && v.terms !== '' && !checkQuantity(v.terms, { places: 0 }) ? addDays(ctx.businessDate, Number(v.terms)) : '';
  return html`<${Wide}><${Form} form=${form} hotkey="F9" submitLabel="Save the delivery"><${Stack}>
    ${!order && html`<${Narrow}><${Select} label="Supplier" required options=${asOptions(inUse(lists.suppliers))} ...${form.field('supplier')} onValue=${(id) => form.set({ supplier: id, terms: String(lists.suppliers.find((s) => s.id === id)?.TermsDays ?? '') })} /><//>`}
    <${Panel} title="What came" action=${html`<strong>${money(net, { currency: true })}</strong>`}><${Stack}>
      ${order && html`<${Row}><${Button} onClick=${() => all((row) => String(row.left))}>All of it came<//><${Button} onClick=${() => all(() => '')}>Clear, I will type it<//><//>`}
      <${LineList} title="What came" rows=${rows} columns=${columnsFor({ form, order, lists, costFor, usualCost, amount, setUnit })} name=${(row) => row.name} sub=${(row) => subOf(row, lists, v)} detail=${(row) => detailOf(row, { form, over: overBy(v, row), isFree: atNoCost(v, row), today: ctx.businessDate, addLot })}
        onRemove=${rows.some((row) => row.free || row.again) ? takeOff : undefined} empty=${{ title: 'No items yet', body: 'Find the first one below.' }} />
      ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
      <${Narrow}><${ItemPicker} label=${order ? 'Something else came too' : 'Add an item'} items=${inUse(lists.items).filter((item) => !order?.lines.some((line) => line.Item === item.id))} units=${lists.units} onPick=${add} onNew=${store.can('create', 'item') && ((name) => setFresh(name))} />
        <${Stack} tight><${Checkbox} label="Write lot numbers and expiry dates" hint="The dates are listed under Expiry dates." ...${form.field('lots')} />
        <${Checkbox} label="The supplier took something off some lines" ...${form.field('cheaper')} /><//><//>
    <//><//>
    <${Narrow}><${Panel} title="Their paper"><${Stack}>
      <${Columns} min=${220}><${TextInput} label="Their delivery or invoice number" ...${form.field('invoice')} /><${QuantityInput} label="Days to pay" unit="days" places=${0} hint=${due ? `To be paid by ${showDate(due)}` : ''} ...${form.field('terms')} />
        <${PlaceSelect} label="Put into" places=${lists.places} ...${form.field('place')} /><${Select} label="Received by" options=${asOptions(inUse(lists.staff))} ...${form.field('by')} value=${v.by || (me.value?.id ?? '')} /><//>
      ${supplier?.ChargesVat && registered.value === false && html`<p class="hint">Type each cost with the VAT in it. Your business is not registered for VAT, so that VAT is part of what the goods cost you.</p>`}
      ${supplier?.ChargesVat && registered.value && html`<${Choice} label="Do the costs on it include VAT?" options=${[{ value: 'yes', label: 'Yes' }, { value: 'no', label: 'No, VAT is added' }]} ...${form.field('vat')} />`}
      ${isOnTop && vat.value && html`<p class="hint">VAT is ${money(dec(bill).sub(net), { currency: true })}, so the bill is <strong>${money(bill, { currency: true })}</strong>. Compare it with their paper.</p>`}
      <${TextInput} label="Note" ...${form.field('note')} />
      <p class="hint">It is entered for today, ${showDate(ctx.businessDate)}.</p>
    <//><//><//>
  <//><//>
  ${fresh !== null && html`<${ItemDialog} ...${{ store, ctx, run, name: fresh }} onSaved=${(id, typed) => { form.set({ extra: [...v.extra, id], [`unit-${id}`]: typed.Unit, [`now-${id}`]: '' }); focusLine(id); }} onClose=${() => setFresh(null)} />`}<//>`;
}

function subOf(row, lists, v) {
  const unit = row.free ? v[`unit-${row.key}`] : row.unit;
  return [row.item?.Code, row.free ? holds(row.item, lists.units, unit) : unit, !row.free && holds(row.item, lists.units, unit)].filter(Boolean).join(', ');
}

function LotBoxes({ row, form, today, addLot }) {
  const expires = form.values[`expires-${row.key}`];
  return html`<${Stack} tight><${Columns} min=${170}><${TextInput} label=${`Lot number of ${row.name}`} ...${form.field(`lot-${row.key}`)} /><${DateInput} label=${`Expiry date of ${row.name}`} ...${form.field(`expires-${row.key}`)} /><//>
    ${expires && expires < today && html`<${Notice} tone="wait" title="This date has passed already">Check the date. If it is right, do not take these goods.<//>`}
    <${Row}><${Button} quiet icon="plus" onClick=${() => addLot(row)}>${row.name.replace(/, lot \d+$/, '')} came in another lot too<//><//><//>`;
}

function detailOf(row, { form, over, isFree, today, addLot }) {
  const lots = form.values.lots && html`<${LotBoxes} ...${{ row, form, today, addLot }} />`;
  const rest = overOf(row, { form, over, isFree });
  return lots || rest ? html`<${Stack} tight>${rest}${lots}<//>` : null;
}

function overOf(row, { form, over, isFree }) {
  const gift = isFree && html`<${Checkbox} label=${`${row.name} came free`} hint="Free goods bring the average cost down." ...${form.field(`gift-${row.key}`)} />`;
  if (over.cmp(0) <= 0) return gift || null;
  return html`${gift}<${Notice} tone="wait" title=${`${qty(over)} more than was still to come`}><div style=${{ maxWidth: '460px' }}><${TextInput} label=${`Why take more ${row.name}?`} ...${form.field(`why-${row.key}`)} required /></div><//>`;
}

function columnsFor({ form, order, lists, costFor, usualCost, amount, setUnit }) {
  const v = form.values;
  const box = (name, row, value) => ({ ...form.field(`${name}-${row.key}`), ...(value !== undefined && { value }), hideLabel: true });
  const costNote = (row) => (!row.free && !checkQuantity(costFor(v, row)) && costFor(v, row) !== '' && !dec(costFor(v, row)).eq(usualCost(v, row)) ? html`<small class="hint">ordered at ${money(usualCost(v, row))}</small>` : null);
  const still = (row) => (row.free ? '' : qty(dec(row.left).sub(read(nowOf(v, row))).max(0)));
  return [
    order && { key: 'ordered', title: 'Ordered', render: (row) => (row.free ? 'No' : row.again ? '' : qty(row.ordered)) }, order && { key: 'before', title: 'Came before', render: (row) => (row.free || row.again ? '' : qty(row.before)) },
    !order && { key: 'unit', title: 'Unit', box: true, text: true, width: 160, phone: 'full', render: (row) => (unitOptions(row.item, lists.units).length > 1 ? html`<${Select} label=${`Unit of ${row.name}`} options=${unitOptions(row.item, lists.units)} ...${box('unit', row)} onValue=${(unit) => setUnit(row, unit)} />` : row.unit) },
    { key: 'now', title: 'Came now', box: true, phone: 'half', render: (row) => html`<${QuantityInput} label=${`Came now: ${row.name}`} onEnter=${toNextBox} ...${box('now', row, nowOf(v, row))} />` },
    order && { key: 'still', title: 'Still to come', render: (row) => html`<strong>${still(row)}</strong>` },
    { key: 'cost', title: 'Cost each', box: true, width: 160, phone: 'half', render: (row) => html`<${MoneyInput} label=${`Cost of ${row.name}`} min="0" onEnter=${toNextBox} ...${box('cost', row, costFor(v, row))} />${costNote(row)}` },
    v.cheaper && { key: 'off', title: 'Taken off', box: true, width: 150, phone: 'half', render: (row) => html`<${MoneyInput} label=${`Taken off ${row.name}`} min="0" onEnter=${toNextBox} ...${box('off', row)} />` },
    { key: 'amount', title: 'Amount', phone: 'half', last: true, render: (row) => money(amount(row)) },
  ];
}
