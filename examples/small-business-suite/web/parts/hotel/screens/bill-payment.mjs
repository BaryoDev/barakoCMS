import { html, Dialog, Button, Facts, Stack, Row, Notice, Form, MoneyInput, TextInput, useForm, useState, dec, money, showTime, showDate } from '../../../shell/kit.mjs';
import { refundPayment, returnDeposit, voidPayment } from '../commands.mjs';
import { DrawerChoice } from './drawer.mjs';
import { Approver, VoidDialog, noApproval, runAgreed } from './approver.mjs';
import { GIVEN_BACK, PAYMENT_KINDS, above, paidBy, paymentName, said, billOf, named } from './common.mjs';

const isOwed = (p) => p.MethodKind === 'OnCredit';

export function PaymentDialog(props) {
  const payment = [...props.data.payments, ...props.data.voided.payments].find((p) => p.id === props.subject);
  const [step, setStep] = useState(props.mode === 'giveBack' ? 'back' : 'show');
  if (!payment) return null;
  if (step === 'void') return html`<${VoidPayment} ...${props} payment=${payment} />`;
  return step === 'show' ? html`<${Show} ...${props} payment=${payment} go=${setStep} />` : html`<${GiveBack} ...${props} payment=${payment} />`;
}

function Show({ data, payment: p, shift, go, onClose }) {
  const kind = paymentName(p);
  const amount = money(p.Amount, { currency: true });
  const isDeposit = p.Kind === 'Deposit';
  const back = isDeposit ? 'Return the deposit' : isOwed(p) ? 'Take it off the account' : 'Give a refund';
  const mayRefund = shift && p.state === 'Posted' && (isDeposit ? above(data.totals.depositHeld) : p.Kind === 'Payment' && above(p.left));
  return html`<${Dialog} open title=${named(kind, p.Number)} onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Close<//>`}><${Stack}>
    ${p.state === 'Voided' && html`<${Notice} tone="neutral" title="This entry was voided">${p.VoidReason}<//>`}
    <${Facts} items=${[
      ['Amount', amount], ['Paid by', paidBy(p)], ['When', showTime(p.PaidAt)], ['Business day', showDate(p.BusinessDate)],
      p.Tendered && ['Cash received', money(p.Tendered)], p.Change && ['Change given', money(p.Change)], p.Reference && ['Reference', p.Reference], p.Bank && ['Bank', p.Bank],
      p.ChequeNumber && ['Cheque number', p.ChequeNumber], above(p.refunded) && ['Already given back', money(p.refunded)], p.Note && ['Note', p.Note]]} />
    ${(mayRefund || p.canVoid) && html`<${Row}>
      ${mayRefund && html`<${Button} onClick=${() => go('back')}>${back}<//>`}
      ${p.canVoid && html`<${Button} danger onClick=${() => go('void')}>Void<//>`}
    <//>`}
    ${!p.canVoid && p.state === 'Posted' && !GIVEN_BACK.includes(p.Kind) && html`<p class="hint">It can no longer be voided because its shift is closed. ${isOwed(p) ? 'Take it off the account instead.' : 'Give the money back instead.'}</p>`}
  <//><//>`;
}

function VoidPayment({ store, ctx, lists, data, run, payment: p, onClose }) {
  const amount = money(p.Amount, { currency: true });
  const kind = isOwed(p) || p.Kind === 'OnAccount' ? 'Entry' : PAYMENT_KINDS[p.Kind];
  const wrong = isOwed(p) ? `${amount} is no longer owed on the account.` : `it says that ${amount} never changed hands.`;
  return html`<${VoidDialog} ...${{ store, ctx, run }} staff=${lists.staff} title=${p.Number ? `Void ${kind.toLowerCase()} ${p.Number}?` : `Void this ${kind.toLowerCase()}?`} body=${`Use this only for a mistake: ${wrong} It stays in the record, crossed out.`} ask="Why is it voided?" submitLabel="Void it" onClose=${onClose}
    byThem command=${voidPayment} input=${{ booking: data.booking.id, payment: p.id }} saved=${said(p.Number ? `${kind} ${p.Number} voided` : `${kind} voided`, `${amount} no longer counts on ${billOf(data.booking)}.`)} />`;
}

function GiveBack({ store, ctx, drawer, lists, data, run, payment: p, onClose }) {
  const isDeposit = p.Kind === 'Deposit';
  const most = dec((isDeposit ? data.totals.depositHeld : p.left) || 0).toFixed(2);
  const over = dec(data.totals.balance).neg();
  const form = useForm({
    initial: { amount: !isDeposit && above(over) && over.cmp(dec(most)) < 0 ? over.toFixed(2) : most, reason: '', ...noApproval },
    submit: async (v) => {
      const input = isDeposit ? { booking: data.booking.id, method: p.Method, amount: v.amount, reason: v.reason.trim() } : { booking: data.booking.id, payment: p.id, amount: v.amount, reason: v.reason.trim() };
      await runAgreed({ store, ctx, run, staff: lists.staff }, isDeposit ? returnDeposit : refundPayment, input, v, true, { saved: said(`${money(v.amount, { currency: true })} ${isOwed(p) ? 'taken off the account of' : 'given back to'} ${data.booking.GuestName}`, `Written on ${billOf(data.booking)}.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${isDeposit ? 'Return the deposit' : isOwed(p) ? 'Take it off the account' : 'Give a refund'} size="small" onClose=${onClose}>
    <${Form} form=${form} submitLabel=${isOwed(p) ? 'Take it off the account' : 'Give the money back'} onCancel=${onClose}><${Stack}>
      <${MoneyInput} label=${isOwed(p) ? 'Amount to take off' : 'Amount to give back'} big required min="0.01" max=${most} hint=${`At most ${money(most)}.`} ...${form.field('amount')} />
      ${!isOwed(p) && html`<${DrawerChoice} drawer=${drawer} label="Out of which drawer?" />`}
      <${TextInput} label="Why?" required ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} />
    <//><//>
  <//>`;
}
