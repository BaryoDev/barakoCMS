import { html, Dialog, Form, Loading, Notice, Stack, dec, useForm, useLoad, useToast } from '../../../shell/kit.mjs';
import { checkItem, itemFields, itemForm, saveItem } from '../../hotel/screens/setup-item-form.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { setPrice } from '../commands.mjs';
import { costsWithoutVat } from '../item-costs.mjs';
import { flat } from './common.mjs';

const NEEDED = ['itemCategory', 'itemUnit', 'itemTerms', 'taxSetting'];

/** Adds an item, or changes one, without leaving the paper at hand. onSaved gets the id and what was typed. */
export function ItemDialog({ store, ctx, run, id, name = '', onSaved, onClose }) {
  const read = useLoad(async () => {
    const types = NEEDED.filter((type) => store.definition(type));
    const [entry, all, ...lists] = await Promise.all([id ? store.get(id) : null, store.list('item'), ...types.map((type) => store.list(type))]);
    return { entry, all: all.map(flat), noVat: entry ? await costsWithoutVat(store, [flat(entry)]) : undefined, lists: Object.fromEntries(types.map((type, i) => [type, lists[i].map(flat)])) };
  }, [store]);
  return html`<${Dialog} open title=${id ? 'Change the item' : 'New item'} size="large" onClose=${onClose}>
    <${Loading} of=${read}>${() => html`<${ItemForm} ...${{ store, ctx, run, name, onSaved, onClose }} ...${read.value} />`}<//>
  <//>`;
}

/** Kept before the item is saved, because the history says what the price was until now. */
async function keepPrice({ store, ctx, run, item, values: { Price, Cost } }) {
  const isSame = (typed, was) => dec(typed || 0).eq(was ?? 0);
  if (!Price || (isSame(Price, item.Price) && isSame(Cost, item.Cost)) || !store.can('create', 'itemPrice')) return;
  await run(setPrice, { item: item.id, cost: Cost || undefined, price: Price, staff: (await staffOf(store, ctx))?.id });
}

function ItemForm({ store, ctx, run, entry, all, lists, noVat, name, onSaved, onClose }) {
  const toast = useToast();
  const maySetPrice = store.can('create', 'itemPrice');
  const form = useForm({
    draft: entry || name ? undefined : 'stock-item',
    initial: { ...itemForm(entry ? flat(entry) : null, lists), ...(!entry && { Name: name }) },
    check: (v) => checkItem(v, { all: all.filter((r) => r.id !== entry?.id), lists }),
    submit: async (v) => {
      if (entry) await keepPrice({ store, ctx, run, item: flat(entry), values: v });
      const staff = (await staffOf(store, ctx))?.id;
      const saved = await saveItem({ store, ctx, run: (command, input) => run(command, { ...input, staff }), entry, values: v, lists });
      const next = maySetPrice || !v.Price ? 'To put stock in, receive a delivery or count it.' : 'It has no price until the owner or a supervisor accepts the one you suggested.';
      toast.good({ title: `${v.Name.trim()} is saved`, detail: entry ? 'Papers already made keep the old cost and price.' : next });
      onSaved?.(entry?.id ?? saved.result.id, v);
      onClose();
    },
  });
  return html`<${Form} form=${form} submitLabel="Save the item" onCancel=${onClose}><${Stack}>
    ${!maySetPrice && html`<${Notice} tone="info" title="The price is only suggested">The owner or a supervisor sets it. Other units with a price are theirs to add too.<//>`}
    ${itemFields(form, lists, entry, store, all, noVat)}<//><//>`;
}
