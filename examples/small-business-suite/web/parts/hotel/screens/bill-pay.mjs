import { html, Dialog, Form, Stack, Columns, Row, Choice, Select, MoneyInput, TextInput, Button, Facts, Notice, useForm, useAction, useRef, dec, money } from '../../../shell/kit.mjs';
import { takePayment, takeDeposit, useDeposit } from '../commands.mjs';
import { DrawerChoice } from './drawer.mjs';
import { AgreedBox, noApproval, runAgreed } from './approver.mjs';
import { above, inUse, said, billOf } from './common.mjs';

const BILLS = ['20', '50', '100', '200', '500', '1000'];
const readable = (text) => /^\d+(\.\d{1,2})?$/.test(text ?? '');

/** The amounts a guest is likely to hand over: the exact amount, then the next round notes. */
export function likelyCash(amount) {
  const due = dec(amount);
  const next = BILLS.map((b) => { const step = dec(b); const left = due.div(step); return left.eq(left.floor()) ? due : left.floor().add(1).mul(step); });
  const found = [];
  for (const x of [due, ...next]) if (!found.some((f) => f.eq(x))) found.push(x);
  return found.sort((a, b) => a.cmp(b)).slice(0, 4).map((x) => x.toFixed(2));
}

export function PayDialog(props) {
  const { mode, subject, data } = props;
  if (mode === 'pay' && subject === 'deposit') return html`<${FromDeposit} ...${props} totals=${data.totals} />`;
  return html`<${Pay} ...${props} deposit=${mode === 'deposit'} />`;
}

function Pay({ store, ctx, run, drawer, data, lists, deposit, onClose }) {
  const { booking, totals } = data;
  const due = above(totals.balance) ? dec(totals.balance).toFixed(2) : '';
  const methods = inUse(lists.payMethod).filter((m) => m.Kind !== 'FromDeposit' && !(deposit && m.Kind === 'OnCredit'));
  const methodOf = (id) => methods.find((m) => m.id === id);
  const cashBox = useRef(null);
  const form = useForm({
    initial: { method: (methods.find((m) => m.Kind === 'Cash') ?? methods[0])?.id ?? '', amount: deposit ? '' : due, tendered: '', reference: '', bank: '', chequeNumber: '', reason: '', ...noApproval },
    check: (v) => ({
      amount: readable(v.amount) && !above(v.amount) ? 'Type an amount above zero.' : !deposit && readable(v.amount) && dec(v.amount).cmp(dec(due || 0)) > 0 ? `Only ${money(due)} is left to pay. Take anything more as a deposit.` : '',
      // The box starts empty, so that Enter right after the window opened saves nothing.
      tendered: methodOf(v.method)?.Kind === 'Cash' && !above(v.tendered) ? 'Type the cash received, or press Exact.' : readable(v.tendered) && readable(v.amount) && dec(v.tendered).cmp(dec(v.amount)) < 0 && 'This is less than the amount to pay. Lower the amount to pay for a part payment.',
      reference: methodOf(v.method)?.NeedsReference && methodOf(v.method).Kind !== 'Cheque' && !v.reference.trim() && 'Type the reference number.',
      chequeNumber: methodOf(v.method)?.Kind === 'Cheque' && !v.chequeNumber.trim() && 'Type the cheque number.',
    }),
    submit: async (v) => {
      const [cash, owed] = ['Cash', 'OnCredit'].map((kind) => methodOf(v.method).Kind === kind);
      const change = cash && readable(v.tendered) ? dec(v.tendered).sub(dec(v.amount)) : dec(0);
      const left = deposit ? null : dec(due).sub(dec(v.amount));
      await runAgreed({ store, ctx, run, staff: lists.staff }, deposit ? takeDeposit : takePayment, {
        booking: booking.id, method: v.method, amount: v.amount, tendered: cash && v.tendered ? v.tendered : null, reference: v.reference.trim(), bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim(), ...(v.reason.trim() && { reason: v.reason.trim() }),
      }, v, false, { saved: said(owed ? `${money(v.amount, { currency: true })} charged to the account of ${booking.GuestName}` : `${deposit ? 'Deposit' : 'Payment'} of ${money(v.amount, { currency: true })} taken from ${booking.GuestName}`,
        [change.isZero() ? '' : `Give ${money(change, { currency: true })} change.`, deposit ? 'It is held for the guest until you use it on the bill.' : left.isZero() ? (owed ? 'The bill is settled, and the amount is owed on the account.' : 'Nothing is left to pay.') : `${money(left, { currency: true })} is left to pay.`].filter(Boolean).join(' ')) });
      onClose();
    },
  });
  const v = form.values;
  const method = methodOf(v.method);
  const list = methods.map((m) => ({ value: m.id, label: m.Name }));
  // What was wrong with another way to pay does not stay on the window.
  const payBy = (id) => form.reset({ ...form.values, method: id });
  const exact = () => { form.set({ tendered: v.amount }); cashBox.current?.focus(); };
  const change = method?.Kind === 'Cash' && readable(v.tendered) && readable(v.amount) ? dec(v.tendered).sub(dec(v.amount)) : null;
  return html`<${Dialog} open title=${deposit ? 'Take a deposit' : 'Take payment'} onClose=${onClose}>
    <${Form} form=${form} big submitLabel=${deposit ? 'Save the deposit' : 'Save the payment'} hotkey="F9" onCancel=${onClose}><${Stack}>
      ${!deposit && html`<${Facts} items=${[['Guest', booking.GuestName], ['Left to pay', money(due || 0, { currency: true })], above(totals.depositHeld) && ['Deposit held', money(totals.depositHeld, { currency: true })]]} />`}
      <${DrawerChoice} drawer=${drawer} />
      ${list.length <= 6 ? html`<${Choice} label="Paid by" required options=${list} ...${form.field('method')} onValue=${payBy} />` : html`<${Select} label="Paid by" required options=${list} ...${form.field('method')} onValue=${payBy} />`}
      <${MoneyInput} label=${deposit ? 'Deposit' : 'Amount to pay'} big required min="0" autoFocus=${deposit} ...${form.field('amount')} />
      ${method?.Kind === 'Cash' && html`<div>
        <${MoneyInput} label="Cash received" big required autoFocus=${!deposit} inputRef=${cashBox} min="0" ...${form.field('tendered')} />
        ${readable(v.amount) && above(v.amount) && html`<div style=${{ marginTop: 'var(--gap)' }}><${Row}><${Button} hotkey="F8" onClick=${exact}>Exact<//>${likelyCash(v.amount).slice(1).map((x) => html`<button type="button" class="chip" key=${x} aria-pressed=${v.tendered === x ? 'true' : 'false'} onClick=${() => form.set({ tendered: x })}>${money(x).replace('.00', '')}</button>`)}<//></div>`}
      </div>`}
      ${change && change.cmp(0) >= 0 && html`<p role="status" style=${{ fontSize: '1.5rem', fontWeight: 650 }}>Change ${money(change, { currency: true })}</p>`}
      ${method?.Kind === 'Cheque' && html`<${Columns} min=${170}><${TextInput} label="Bank" ...${form.field('bank')} /><${TextInput} label="Cheque number" required ...${form.field('chequeNumber')} /><//>`}
      ${method && !['Cash', 'Cheque'].includes(method.Kind) && html`<${TextInput} label="Reference number" required=${Boolean(method.NeedsReference)} ...${form.field('reference')} />`}
      ${method?.Kind === 'OnCredit' && html`<${Notice} tone="info" title="No money is received now">The amount is charged to the guest's account, to be paid later.<//>`}
      ${/* Only the command knows what is already owed, so the box shows once it says that the limit is passed. */ method?.Kind === 'OnCredit' && html`<${AgreedBox} ...${{ store, ctx, form, staff: lists.staff }} when=${false} reasonLabel="Why may it go on account?" />`}
    <//><//>
  <//>`;
}

function FromDeposit({ run, data, totals, onClose, open }) {
  const act = useAction();
  const amount = dec(totals.depositHeld).cmp(dec(totals.balance)) > 0 ? dec(totals.balance) : dec(totals.depositHeld);
  const left = dec(totals.balance).sub(amount);
  const go = () => act.go(async () => {
    await run(useDeposit, { booking: data.booking.id, amount: amount.toFixed(2) }, { saved: said(`Deposit of ${money(amount, { currency: true })} used on ${billOf(data.booking)}`, left.isZero() ? 'Nothing is left to pay.' : `${money(left, { currency: true })} is left to pay.`) });
    onClose();
  });
  return html`<${Dialog} open title="Use the deposit" size="small" onClose=${onClose} footer=${html`<${Button} onClick=${() => open('pay')}>Take other payment<//><${Button} main busy=${act.busy} onClick=${go}>Use ${money(amount)}<//>`}>
    <${Facts} items=${[['Deposit held', money(totals.depositHeld, { currency: true })], ['Left to pay now', money(totals.balance, { currency: true })], ['Left to pay after', money(left, { currency: true })]]} />
  <//>`;
}
