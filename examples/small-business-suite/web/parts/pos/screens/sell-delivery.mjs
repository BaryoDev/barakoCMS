import { html, Button, Columns, DateInput, Dialog, Form, Notice, Stack, TextInput, useForm } from '../../../shell/kit.mjs';

/** Where the goods of this sale go. The sale is paid and leaves the stock like any other. */
export function DeliveryDialog({ ctx, ticket, change, account, onCustomer, onClose }) {
  const now = ticket.delivery;
  const form = useForm({
    initial: { to: now?.to ?? account.address, on: now?.on ?? ctx.businessDate, note: now?.note ?? '' },
    submit: (v) => { change({ delivery: { to: v.to.trim(), on: v.on, note: v.note.trim() } }); onClose(); },
  });
  const none = () => { change({ delivery: null }); onClose(); };
  if (!ticket.customer) {
    return html`<${Dialog} open size="small" title="Delivery" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//>`}>
      <${Notice} tone="wait" title="Who are the goods for?" action=${html`<${Button} main onClick=${onCustomer}>Choose the customer<//>`}>Only a sale to a named customer can be delivered.<//><//>`;
  }
  return html`<${Dialog} open title=${`Delivery for ${account.name}`} onClose=${onClose}><${Form} form=${form} submitLabel="Deliver this sale" onCancel=${onClose}><${Stack}>
    <${TextInput} label="Deliver to" required multiline autoFocus hint="Street, barangay and town, as the driver needs it." ...${form.field('to')} />
    <${Columns} min=${200}><${DateInput} label="Deliver on" min=${ctx.businessDate} ...${form.field('on')} /><${TextInput} label="Instruction for the driver" ...${form.field('note')} /><//>
    <p class="hint">The sales order and the delivery slip can be printed when the sale is saved.</p>
    ${now && html`<div><${Button} quiet icon="close" onClick=${none}>Not for delivery<//></div>`}
  <//><//><//>`;
}
