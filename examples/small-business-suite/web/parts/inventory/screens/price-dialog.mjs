import { html, Choice, Dialog, Facts, Form, MoneyInput, Notice, QuantityInput, Select, Stack, TextInput, checkMoney, dec, money, qty, useForm, useToast } from '../../../shell/kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { setPrice, suggestPrice, workPrice } from '../commands.mjs';
import { above } from './common.mjs';

const WAYS = [{ value: 'markup', label: 'From the cost and a mark-up' }, { value: 'price', label: 'I type the price' }];
export const percent = (value) => (value === null ? 'No cost to compare with' : `${qty(value)}%`);

/** Sets the price of an item, or of one of its other units, or suggests it when the person may not set one. What is shown while typing is worked out the way it will be saved. `cost`, and `markup` or `price`, are what to start from, for goods that came in at another cost. */
export function PriceDialog({ store, ctx, run, item, units, cost = item.Cost, markup = '', price = '', onSaved, onClose }) {
  const toast = useToast();
  const maySet = store.can('create', 'itemPrice');
  const own = units.filter((unit) => unit.Item === item.id);
  const unitOf = (v) => own.find((unit) => unit.id === v.unit);
  const costOf = (v) => (unitOf(v) ? dec(item.Cost ?? 0).mul(unitOf(v).Factor).round(4).toNumber() : v.cost === '' ? 0 : v.cost);
  const wanted = (v) => (v.way === 'markup' ? { markup: v.markup } : { price: v.price });
  const worked = (v) => { try { return workPrice(store, { cost: costOf(v), ...wanted(v) }); } catch { return null; } };
  const form = useForm({
    initial: { unit: '', way: above(cost) && price === '' ? 'markup' : 'price', cost: cost === undefined || cost === null ? '' : String(cost), markup, price, reason: '' },
    check: (v) => ({ cost: v.way === 'markup' && !checkMoney(v.cost) && !above(costOf(v)) && 'Type the cost first.', markup: v.way === 'markup' && (v.markup === '' || !worked(v)) && above(costOf(v)) && 'Type the mark-up, such as 15.', price: v.way === 'price' && (v.price === '' || !worked(v)) && 'Type the price.' }),
    submit: async (v) => {
      const { result } = await run(maySet ? setPrice : suggestPrice, { item: item.id, unit: v.unit || undefined, cost: v.unit || v.cost === '' ? undefined : v.cost, ...wanted(v), staff: (await staffOf(store, ctx))?.id, reason: v.reason.trim() || undefined });
      if (maySet) await store.update(result.update.id, result.update.data);
      const price = `${money(result.price, { currency: true })} for one ${unitOf(v)?.Name ?? item.Unit}`;
      toast.good(maySet ? { title: `${item.Name} now costs ${price}`, detail: result.markup === null ? '' : `The mark-up is ${percent(result.markup)}.` } : { title: `You suggested ${price}`, detail: 'The price changes when the owner or a supervisor accepts it.' });
      onSaved();
      onClose();
    },
  });
  const v = form.values;
  const now = worked(v);
  return html`<${Dialog} open title=${maySet ? `Price of ${item.Name}` : `Suggest a price for ${item.Name}`} onClose=${onClose}><${Form} form=${form} hotkey="F9" submitLabel=${maySet ? 'Save the price' : 'Suggest this price'} onCancel=${onClose}><${Stack}>
    <${Facts} items=${[['Price now', (unitOf(v) ?? item).Price ? money((unitOf(v) ?? item).Price, { currency: true }) : 'No price']]} />
    ${own.length > 0 && html`<${Select} label="For one" options=${[{ value: '', label: item.Unit }, ...own.map((unit) => ({ value: unit.id, label: unit.Name }))]} ...${form.field('unit')} />`}
    ${v.unit ? html`<${Facts} items=${[['Cost', `${money(costOf(v), { currency: true })}, for ${qty(unitOf(v).Factor)} ${item.Unit}`]]} />` : html`<${MoneyInput} label="Cost" min="0" ...${form.field('cost')} />`}
    ${v.unit && form.errors.cost && html`<${Notice} tone="bad" live title=${form.errors.cost} />`}
    <${Choice} label="How" options=${WAYS} ...${form.field('way')} />
    ${v.way === 'markup' ? html`<${QuantityInput} label="Mark-up" big unit="%" places=${2} required ...${form.field('markup')} />` : html`<${MoneyInput} label="Price" big min="0" required ...${form.field('price')} />`}
    <p aria-live="polite">${now ? html`Price <strong>${money(now.price, { currency: true })}</strong>, mark-up <strong>${percent(now.markup)}</strong>` : 'The price and the mark-up are shown here.'}</p>
    <${TextInput} label="Reason" ...${form.field('reason')} />
  <//><//><//>`;
}
