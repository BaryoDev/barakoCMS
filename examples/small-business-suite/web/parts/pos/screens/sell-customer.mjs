import { html, Button, Columns, Dialog, Form, MoneyInput, Notice, SearchPicker, Stack, TextInput, matchOptions, useForm, useMemo, useState, useToast } from '../../../shell/kit.mjs';
import { splitName } from '../../hotel/screens/guest-fields.mjs';
import { addCustomer } from './noted.mjs';
import { isManager } from './approve.mjs';
import { customerName } from './common.mjs';
import { creditText } from './sell-parts.mjs';
import { withCustomer } from './ticket.mjs';

const optionsOf = (customers) => customers.map(({ id, data }) => ({ id, title: customerName(data), sub: [data.Company && [data.FirstName, data.LastName].filter(Boolean).join(' '), data.Phone, data.Address].filter(Boolean).join(', '), search: data.LastName }))
  .sort((a, b) => a.title.localeCompare(b.title));

/** Looks a customer up as soon as the list is read. With the list as options, Enter pressed before that would offer to add somebody who is in it. */
function useCustomerSearch(store) {
  return useMemo(() => {
    let read = null;
    return async (text) => {
      read ??= store.list('customer', { state: 'Active' }).then(optionsOf);
      try { return matchOptions(await read, text); } catch (error) { read = null; throw error; }
    };
  }, [store]);
}

export function CustomerDialog({ store, ctx, run, ticket, change, account, onClose }) {
  const find = useCustomerSearch(store);
  const [fresh, setFresh] = useState(null);
  const toast = useToast();
  const pick = (id) => {
    const next = withCustomer(ticket, id);
    if (ticket.delivery && !next.delivery) toast.info({ title: 'The delivery was for another customer', detail: 'Press Delivery to fill it in again.' });
    change(next);
    onClose();
  };
  if (fresh !== null) return html`<${NewCustomer} ...${{ ctx, run, typed: fresh, onClose }} onSaved=${pick} />`;
  return html`<${Dialog} open title="Customer" onClose=${onClose} footer=${html`
      ${ticket.customer && html`<${Button} onClick=${() => pick('')}>Walk-in customer<//>`}<${Button} onClick=${onClose}>Keep ${account.name || 'walk-in customer'}<//>`}><${Stack}>
    ${ticket.customer && html`<${Notice} tone="info" title=${account.name}>${creditText(account)}<//>`}
    <${SearchPicker} label="Find a customer" autoFocus value="" onValue=${() => {}} find=${find} onPick=${(o) => pick(o.id)} clearOnPick placeholder="Name or phone number"
      hint="Not in the list? Type the full name, then choose Add new customer." create=${{ label: 'Add new customer', onCreate: setFresh }} />
  <//><//>`;
}

export function NewCustomer({ ctx, run, typed = '', onSaved, onClose }) {
  const form = useForm({
    initial: { ...splitName(typed), Company: '', Phone: '', Address: '', CreditLimit: '' },
    submit: async (v) => {
      const done = await run(addCustomer, v, { saved: { title: `${customerName(v)} is in the customer list` } });
      onSaved(done.result.id);
    },
  });
  return html`<${Dialog} open title="Add a customer" onClose=${onClose}><${Form} form=${form} submitLabel="Save the customer" onCancel=${onClose}><${Stack}>
    <${Columns} min=${200}>
      <${TextInput} label="First name" ...${form.field('FirstName')} /><${TextInput} label="Last name" required ...${form.field('LastName')} />
      <${TextInput} label="Business name" ...${form.field('Company')} /><${TextInput} label="Phone" type="tel" ...${form.field('Phone')} />
    <//>
    <${TextInput} label="Address" ...${form.field('Address')} />
    ${isManager(ctx) ? html`<${MoneyInput} label="Credit limit" min="0" hint="Up to this amount a cashier may sell on account. Without a limit each time needs an approval." ...${form.field('CreditLimit')} />` : html`<p class="hint">The owner or a supervisor sets the credit limit. Until then each sale on account needs their approval.</p>`}
  <//><//><//>`;
}
