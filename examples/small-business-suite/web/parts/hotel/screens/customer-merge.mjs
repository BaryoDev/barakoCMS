import { html, Dialog, Form, Stack, Choice, SearchPicker, TextInput, Notice, useForm, useLoad, useMemo, useRef, useToast, money } from '../../../shell/kit.mjs';
import { mergeCustomers } from '../commands.mjs';
import { CUSTOMER_FIELDS } from '../commands/customers.mjs';
import { flat, guestName, said } from './common.mjs';
import { useGuests } from './guest-fields.mjs';

const LABELS = { LastName: 'Last name', FirstName: 'First name', Company: 'Company', Phone: 'Phone', Email: 'Email', Address: 'Address', Nationality: 'Nationality', BirthDate: 'Birth date', IdKind: 'Kind of ID', IdNumber: 'ID number', CreditLimit: 'Credit limit', Notes: 'Notes' };
const has = (x) => x !== undefined && x !== null && x !== '';
const shown = (name, value) => (name === 'CreditLimit' ? money(value) : String(value));

/** Two entries for one person become one. Only what differs is asked. */
export function MergeDialog({ store, ctx, run, keep, onClose, onDone }) {
  const toast = useToast();
  const guests = useGuests(store);
  const { find } = guests;
  const withoutKept = useMemo(() => find && (async (text) => (await find(text)).filter((o) => o.id !== keep.id)), [find, keep.id]);
  const compared = useRef('');
  const form = useForm({
    initial: { merge: '', take: [], reason: '' },
    check: (v) => ({ merge: !v.merge ? 'Choose the other entry of the same person.' : compared.current !== v.merge && 'The other entry is still being read. Try again in a moment.' }),
    submit: async (v) => {
      const { result } = await run(mergeCustomers, { keep: keep.id, merge: v.merge, take: v.take, reason: v.reason.trim() }, { saved: said(`The two entries of ${guestName(keep)} are one now`, 'Everything booked or bought under both is found there.') });
      // The two entries are one already. If the details cannot be copied now, say so instead of asking to merge again.
      if (result.update) await store.update(result.update.id, result.update.data).catch(() => toast.bad({ title: 'The details were not copied', detail: `Open ${guestName(keep)} and change them by hand.` }));
      onDone();
    },
  });
  const v = form.values;
  const chosen = useLoad(async () => (v.merge ? flat(await store.get(v.merge)) : null), [store, v.merge]);
  const other = chosen.value?.id === v.merge ? chosen.value : null;
  compared.current = other?.id;
  const differ = other ? CUSTOMER_FIELDS.filter((name) => has(keep[name]) && has(other[name]) && String(keep[name]) !== String(other[name])) : [];
  const take = (name, on) => form.set({ take: on ? [...v.take, name] : v.take.filter((x) => x !== name) });
  return html`<${Dialog} open title=${`Merge into ${guestName(keep)}`} onClose=${onClose}><${Form} form=${form} submitLabel="Merge the two" onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <${SearchPicker} label="Which entry is the same person?" name="merge" required placeholder="Type a name or phone number" options=${guests.options.filter((o) => o.id !== keep.id)} find=${withoutKept} value=${v.merge} onValue=${(merge) => form.set({ merge, take: [] })} error=${form.errors.merge} />
    ${other && differ.map((name) => html`<${Choice} key=${name} label=${LABELS[name]} value=${v.take.includes(name) ? 'other' : 'keep'} onValue=${(x) => take(name, x === 'other')} options=${[{ value: 'keep', label: shown(name, keep[name]) }, { value: 'other', label: shown(name, other[name]) }]} />`)}
    ${other && html`<${Notice} tone="wait" title="This cannot be undone">Every booking, sale and payment of both is found under ${guestName(keep)}. What is empty here is filled in from the other entry.<//>`}
    <${TextInput} label="Why?" ...${form.field('reason')} placeholder="Written down twice" />
  <//><//><//>`;
}
