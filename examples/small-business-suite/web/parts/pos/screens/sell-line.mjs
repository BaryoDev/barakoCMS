import { html, Button, Dialog, Form, MoneyInput, QuantityInput, Row, Stack, TextInput, checkMoney, checkQuantity, dec, money, useForm, useState } from '../../../shell/kit.mjs';
import { ApprovalFields, agreeOn, noApproval } from './approve.mjs';
import { changeLine, isChanged } from './ticket.mjs';

export function LineDialog(props) {
  const [mode, setMode] = useState('quantity');
  return mode === 'price' ? html`<${PriceForm} ...${props} />` : html`<${QuantityForm} ...${props} onPrice=${() => setMode('price')} />`;
}

function QuantityForm({ line, change, onPrice, onTakeOff, onClose }) {
  const form = useForm({
    initial: { qty: line.qty },
    check: (v) => ({ qty: checkQuantity(v.qty, { required: true }) || (dec(v.qty).isZero() ? 'The quantity must be more than zero. To take the line off, press Take it off.' : '') }),
    submit: (v) => { change((now) => changeLine(now, line.key, { qty: v.qty })); onClose(); },
  });
  return html`<${Dialog} open size="small" title=${line.name} onClose=${onClose}><${Form} form=${form} submitLabel="Save the quantity"><${Stack}>
    <${QuantityInput} label="Quantity" hint="A lower quantity is listed in Reports, Activity." unit=${line.unitName} buttons required autoFocus ...${form.field('qty')} />
    <${Row}><${Button} onClick=${onPrice}>Change the price<//><${Button} danger icon="trash" onClick=${onTakeOff}>Take it off<//><//>
  <//><//><//>`;
}

function PriceForm({ store, ctx, staff, ticket, line, change, onClose }) {
  const first = line.keptPrice ?? line.first;
  const form = useForm({
    initial: { price: '', priceReason: '', ...noApproval },
    check: (v) => ({ price: checkMoney(v.price, { required: true, min: 0 }) }),
    submit: async (v) => {
      const changed = changeLine(ticket, line.key, { price: v.price, priceReason: v.priceReason.trim() });
      change({ ...changed, ...await agreeOn({ ...ticket, ...changed }, v, { store, ctx, staff }) });
      onClose();
    },
  });
  const back = () => { change((now) => changeLine(now, line.key, { price: undefined, priceReason: undefined })); onClose(); };
  return html`<${Dialog} open size="small" title=${`Price of ${line.name}`} onClose=${onClose}><${Form} form=${form} submitLabel="Use this price" onCancel=${onClose} cancelLabel="Go back"
    more=${isChanged(line) && html`<${Button} onClick=${back}>Back to ${money(first)}<//>`}><${Stack}>
    <${MoneyInput} label=${`New price for one ${line.unitName}`} hint=${`The price in the list is ${money(first)}. It stays on record.`} required min="0" autoFocus ...${form.field('price')} />
    <${TextInput} label="Why?" required ...${form.field('priceReason')} />
    <${ApprovalFields} ...${{ store, ctx, staff, form }} />
  <//><//><//>`;
}
