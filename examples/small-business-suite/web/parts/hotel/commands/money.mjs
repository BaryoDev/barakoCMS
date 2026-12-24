// The one place that says what is owed on a booking.
import { ZERO, sumOf } from './common.mjs';

const ofKind = (payments, kind) => sumOf(payments.filter((p) => p.Kind === kind), 'Amount');

/** lines and payments are the posted ones only. */
export function owedOn(lines, payments) {
  const charges = sumOf(lines, 'LineTotal');
  const refunded = ofKind(payments, 'Refund');
  const used = ofKind(payments, 'DepositUse');
  const paid = ofKind(payments, 'Payment').add(used).sub(refunded);
  const depositHeld = ofKind(payments, 'Deposit').sub(used).sub(ofKind(payments, 'DepositReturn'));
  return { charges, paid, refunded, depositHeld, balance: charges.sub(paid) };
}

const PAID_OUT = new Set(['Refund', 'DepositReturn']);
export const isPaidOut = (payment) => PAID_OUT.has(payment.Kind);

/** Money that passed over the desk: not a deposit used, which came in earlier, and not a charge on credit or to a room. */
export const isMoney = (payment) => !['FromDeposit', 'OnCredit', 'ToRoom'].includes(payment.MethodKind);

export function moneyBy(payments, wanted = () => true) {
  const rows = payments.filter((p) => isMoney(p) && wanted(p));
  const paidOut = sumOf(rows.filter(isPaidOut), 'Amount');
  const received = sumOf(rows.filter((p) => !isPaidOut(p)), 'Amount');
  return { received, paidOut, net: received.sub(paidOut), count: rows.length };
}

/** What a customer still owes on account for one booking: charged, less taken off again, less paid later. */
export function creditLeft(payments) {
  const onCredit = payments.filter((p) => p.MethodKind === 'OnCredit');
  return ofKind(onCredit, 'Payment').sub(ofKind(onCredit, 'Refund')).sub(ofKind(payments, 'OnAccount'));
}

export const refundsOf = (payments, id) => payments.reduce((total, p) => (p.Kind === 'Refund' && p.RefundOf === id ? total.add(p.Amount) : total), ZERO);
