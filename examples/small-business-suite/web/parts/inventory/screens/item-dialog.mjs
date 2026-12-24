import { html, Dialog, Form, Loading, Stack, useForm, useLoad, useToast } from '../../../shell/kit.mjs';
import { checkItem, itemFields, itemForm, saveItem } from '../../hotel/screens/setup-item-form.mjs';
import { flat } from './common.mjs';

const NEEDED = ['itemCategory', 'itemUnit', 'itemTerms', 'taxSetting'];

/** Adds an item, or changes one, without leaving the paper at hand. onSaved gets the id and what was typed. */
export function ItemDialog({ store, ctx, run, id, name = '', onSaved, onClose }) {
  const read = useLoad(async () => {
    const types = NEEDED.filter((type) => store.definition(type));
    const [entry, all, ...lists] = await Promise.all([id ? store.get(id) : null, store.list('item'), ...types.map((type) => store.list(type))]);
    return { entry, all: all.map(flat), lists: Object.fromEntries(types.map((type, i) => [type, lists[i].map(flat)])) };
  }, [store]);
  return html`<${Dialog} open title=${id ? 'Change the item' : 'New item'} size="large" onClose=${onClose}>
    <${Loading} of=${read}>${() => html`<${ItemForm} ...${{ store, ctx, run, name, onSaved, onClose }} ...${read.value} />`}<//>
  <//>`;
}

function ItemForm({ store, ctx, run, entry, all, lists, name, onSaved, onClose }) {
  const toast = useToast();
  const form = useForm({
    draft: entry || name ? undefined : 'stock-item',
    initial: { ...itemForm(entry ? flat(entry) : null, lists), ...(!entry && { Name: name }) },
    check: (v) => checkItem(v, { all: all.filter((r) => r.id !== entry?.id), lists }),
    submit: async (v) => {
      const saved = await saveItem({ store, ctx, run, entry, values: v, lists });
      toast.good({ title: `${v.Name.trim()} is saved`, detail: entry ? 'Papers already made keep the old cost and price.' : 'To put stock in, receive a delivery or count it.' });
      onSaved?.(entry?.id ?? saved.result.id, v);
      onClose();
    },
  });
  return html`<${Form} form=${form} submitLabel="Save the item" onCancel=${onClose}><${Stack}>${itemFields(form, lists, entry, store)}<//><//>`;
}
