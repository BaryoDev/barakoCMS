import { html, Dialog, Button, Facts, Stack, Row, Notice, Form, MoneyInput, TextInput, useForm, useState, useConfirm, useAction, dec, money, showTime, showDate } from '../../../shell/kit.mjs';
import { refundPayment, returnDeposit, voidPayment } from '../commands.mjs';
import { GIVEN_BACK, PAYMENT_KINDS, above, paidBy, said } from './common.mjs';

export function PaymentDialog(props) {
  const payment = [...props.data.payments, ...props.data.voided.payments].find((p) => p.id === props.subject);
  const [step, setStep] = useState(props.mode === 'giveBack' ? 'back' : 'show');
  if (!payment) return null;
  return step === 'show' ? html`<${Show} ...${props} payment=${payment} go=${setStep} />` : html`<${GiveBack} ...${props} payment=${payment} />`;
}

function Show({ data, run, payment: p, shift, go, onClose }) {
  const ask = useConfirm();
  const act = useAction();
  const kind = PAYMENT_KINDS[p.Kind];
  const amount = money(p.Amount, { currency: true });
  const remove = () => act.go(async () => {
    const yes = await ask({ title: `Void ${kind.toLowerCase()} ${p.Number}?`, body: `Use this only for a mistake: it says that ${amount} never changed hands. It stays in the record, crossed out.`, confirmLabel: 'Void it', danger: true, reason: 'Why is it voided?' });
    if (!yes) return;
    await run(voidPayment, { booking: data.booking.id, payment: p.id, reason: yes.reason }, { saved: said(`${kind} ${p.Number} voided`, `${amount} no longer counts on bill ${data.booking.Number}.`) });
    onClose();
  });
  const isDeposit = p.Kind === 'Deposit';
  const mayRefund = shift && p.state === 'Posted' && (isDeposit ? above(data.totals.depositHeld) : p.Kind === 'Payment' && above(p.left));
  return html`<${Dialog} open title=${`${kind} ${p.Number ?? ''}`} onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Close<//>`}><${Stack}>
    ${p.state === 'Voided' && html`<${Notice} tone="neutral" title="This entry was voided">${p.VoidReason}<//>`}
    <${Facts} items=${[
      ['Amount', amount], ['Paid by', paidBy(p)], ['When', showTime(p.PaidAt)], ['Business day', showDate(p.BusinessDate)],
      p.Tendered && ['Cash received', money(p.Tendered)], p.Change && ['Change given', money(p.Change)], p.Reference && ['Reference', p.Reference], p.Bank && ['Bank', p.Bank],
      p.ChequeNumber && ['Cheque number', p.ChequeNumber], above(p.refunded) && ['Already given back', money(p.refunded)], p.Note && ['Note', p.Note]]} />
    ${(mayRefund || p.canVoid) && html`<${Row}>
      ${mayRefund && html`<${Button} onClick=${() => go('back')}>${isDeposit ? 'Return the deposit' : 'Give a refund'}<//>`}
      ${p.canVoid && html`<${Button} danger busy=${act.busy} onClick=${remove}>Void<//>`}
    <//>`}
    ${!p.canVoid && p.state === 'Posted' && !GIVEN_BACK.includes(p.Kind) && html`<p class="hint">It can no longer be voided because its shift is closed. Give the money back instead.</p>`}
  <//><//>`;
}

function GiveBack({ data, run, payment: p, onClose }) {
  const isDeposit = p.Kind === 'Deposit';
  const most = dec((isDeposit ? data.totals.depositHeld : p.left) || 0).toFixed(2);
  const over = dec(data.totals.balance).neg();
  const form = useForm({
    initial: { amount: !isDeposit && above(over) && over.cmp(dec(most)) < 0 ? over.toFixed(2) : most, reason: '' },
    submit: async (v) => {
      const input = isDeposit ? { booking: data.booking.id, method: p.Method, amount: v.amount, reason: v.reason.trim() } : { booking: data.booking.id, payment: p.id, amount: v.amount, reason: v.reason.trim() };
      await run(isDeposit ? returnDeposit : refundPayment, input, { saved: said(`${money(v.amount, { currency: true })} given back to ${data.booking.GuestName}`, `Written on bill ${data.booking.Number}.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${isDeposit ? 'Return the deposit' : 'Give a refund'} size="small" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Give the money back" onCancel=${onClose}><${Stack}>
      <${MoneyInput} label="Amount to give back" big required min="0.01" max=${most} hint=${`At most ${money(most)}.`} ...${form.field('amount')} />
      <${TextInput} label="Why?" required ...${form.field('reason')} />
    <//><//>
  <//>`;
}
