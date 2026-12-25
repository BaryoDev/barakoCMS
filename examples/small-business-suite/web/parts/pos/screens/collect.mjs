import { html, Button, Choice, Columns, Dialog, Form, MoneyInput, Notice, Stack, TextInput, checkMoney, dec, money, useForm, useLoad, useRef } from '../../../shell/kit.mjs';
import { newPayment, savedSoFar, takeAll } from '../../shared/in-parts.mjs';
import { above } from './common.mjs';
import { collectNoted } from './noted.mjs';
import { standingOf, stillOwed } from './still-owed.mjs';

const readable = (text) => Boolean(text) && !checkMoney(text, { min: 0 });

export const moneyMethods = (methods) => methods.filter((m) => !m.Inactive && !['OnCredit', 'FromDeposit'].includes(m.Kind));
/** Another way to pay asks other things, so what was wrong with the first one is no longer said. What was typed stays. */
export const chooseWay = (form) => (method) => form.reset({ ...form.values, method });
export const checkSlip = (method, v) => ({
  reference: v.reference.replace(/\D/g, '').length >= 12 && method?.Kind === 'Card' ? 'Never type the whole card number here. Type the approval code on the slip.' : method?.NeedsReference && !v.reference.trim() && 'Type the reference number.',
  chequeNumber: method?.Kind === 'Cheque' && !v.chequeNumber.trim() && 'Type the cheque number.',
});

export function SlipFields({ form, method }) {
  if (!method || method.Kind === 'Cash') return null;
  if (method.Kind === 'Cheque') return html`<${Columns} min=${170}><${TextInput} label="Bank" ...${form.field('bank')} /><${TextInput} label="Cheque number" required ...${form.field('chequeNumber')} /><//>`;
  return html`<${TextInput} label=${method.Kind === 'Card' ? 'Approval code on the slip' : 'Reference number'} required=${Boolean(method.NeedsReference)} autoComplete="off" ...${form.field('reference')} />`;
}

/** Money for what was bought earlier: one sale, or with only a customer the oldest sales first. */
export function CollectDialog({ store, ctx, run, me, methods, customer, sale, name, owed, onClose }) {
  const offered = moneyMethods(methods);
  const methodOf = (id) => offered.find((m) => m.id === id);
  const cashBox = useRef(null);
  const so = useRef(newPayment()).current;
  const { value: standing } = useLoad(() => standingOf(store, customer, ctx), [store, customer]);
  const form = useForm({
    initial: { method: offered[0]?.id ?? '', amount: dec(owed).toFixed(2), tendered: '', reference: '', bank: '', chequeNumber: '' },
    check: (v) => ({
      amount: readable(v.amount) && (!above(v.amount) ? 'Type an amount above zero.' : dec(v.amount).cmp(dec(owed)) > 0 && `Only ${money(owed)} is owed.`),
      tendered: methodOf(v.method)?.Kind === 'Cash' && (!v.tendered.trim() || (readable(v.tendered) && !above(v.tendered))) ? 'Type the cash received, or press Exact.' : readable(v.tendered) && readable(v.amount) && dec(v.tendered).cmp(dec(v.amount)) < 0 && 'This is less than the amount to pay. Lower the amount for a part payment.', ...checkSlip(methodOf(v.method), v),
    }),
    submit: async (v) => {
      const cash = methodOf(v.method).Kind === 'Cash';
      // After a refusal in the middle others may have paid or bought meanwhile.
      const before = { taken: so.taken, standing: so.paid.length > 0 ? await standingOf(store, customer, ctx) : standing };
      await takeAll(run, collectNoted, { customer, ...(sale && { sale }), by: me?.id, method: v.method, amount: v.amount, ...(cash ? { tendered: v.tendered } : { reference: v.reference.trim(), bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim() }) }, {
        so, onPart: form.set,
        saved: ({ result: r }) => ({ title: `${money(r.amount, { currency: true })} collected from ${name}`, detail: [above(r.change) && `Give ${money(r.change, { currency: true })} change.`, stillOwed({ standing: before.standing, amount: dec(r.amount).sub(before.taken), left: r.left, onSale: Boolean(sale) })].filter(Boolean).join(' ') }),
      });
      onClose();
    },
  });
  const v = form.values;
  const partly = !form.busy && savedSoFar(so, (amount) => money(amount, { currency: true }));
  const method = methodOf(v.method);
  const exact = () => { form.set({ tendered: v.amount }); cashBox.current?.focus(); };
  const change = method?.Kind === 'Cash' && readable(v.tendered) && readable(v.amount) ? dec(v.tendered).sub(dec(v.amount)) : null;
  return html`<${Dialog} open title=${`Collect from ${name}`} onClose=${onClose}><${Form} form=${form} big submitLabel="Save the payment" onCancel=${onClose}><${Stack}>
    ${partly && html`<${Notice} tone="wait" live title=${partly.title}>${partly.body}<//>`}
    <${Notice} tone="info" title=${`${money(owed, { currency: true })} is owed`}>${sale ? 'On this sale.' : 'The oldest sale is paid first.'}<//>
    <${Choice} label="Paid by" required options=${offered.map((m) => ({ value: m.id, label: m.Name }))} ...${form.field('method')} onValue=${chooseWay(form)} />
    <${MoneyInput} label="Amount to pay" big required min="0" ...${form.field('amount')} />
    ${method?.Kind === 'Cash' && html`<div><${MoneyInput} label="Cash received" big required autoFocus inputRef=${cashBox} min="0" ...${form.field('tendered')} />
      <div style=${{ marginTop: 'var(--gap)' }}><${Button} hotkey="F8" onClick=${exact}>Exact<//></div></div>`}
    <${SlipFields} form=${form} method=${method} />
    ${change && change.cmp(0) >= 0 && html`<p role="status" style=${{ fontSize: '1.75rem', fontWeight: 650 }}>Change ${money(change)}</p>`}
  <//><//><//>`;
}
