// Money at the desk. Every entry belongs to an open shift and takes that shift's business date, whatever the clock says.
import {
  ZERO, amountFrom, command, create, fail, getOne, isBlank, listAll, loadFolio, nowText, peso, reasonOf, stored, sumOf, transition,
} from './common.mjs';
import { isApproval } from '../../shared/approval.mjs';
import { owedOnAccount } from '../../shared/credit.mjs';
import { drawerWarnings } from '../../shared/drawer.mjs';
import { overLimit, stayAccounts } from './accounts.mjs';
import { approval, billOf, note } from './approvals.mjs';
import { currentCustomer, nameOf } from './customers.mjs';
import { creditLeft, owedOn, refundsOf } from './money.mjs';
import { findMethod } from '../../shared/pay-methods.mjs';

const NEEDS_SHIFT = 'Open a shift first. Money can be taken only while a shift is open.';

export async function openShiftOf(store, ctx) {
  const shift = await getOne(store, 'shift', ctx.shift, NEEDS_SHIFT, 'shift');
  if (shift.state !== 'Open') fail('This shift is closed. Open a new shift first.', 'shift');
  return shift;
}

export async function methodOf(store, wanted) {
  if (isBlank(wanted)) fail('Choose how it is paid.', 'method');
  const methods = await listAll(store, 'payMethod');
  return findMethod(methods, wanted) ?? fail('Choose how it is paid.', 'method');
}

const nextSeq = (payments) => payments.reduce((most, p) => Math.max(most, p.Seq ?? 0), 0) + 1;

function positive(value) {
  const amount = amountFrom(value) ?? fail('Write the amount.', 'amount');
  if (amount.cmp(0) <= 0) fail('The amount must be above zero.', 'amount');
  return amount;
}

/** The number of a cheque is its reference. */
function mustHaveReference(method, { reference, chequeNumber }) {
  const isMissing = (text) => isBlank(String(text ?? '').trim());
  if (!method.NeedsReference || !isMissing(reference)) return;
  if (method.Kind !== 'Cheque') fail(`Write the reference number of the ${method.Name} payment.`, 'reference');
  if (isMissing(chequeNumber)) fail('Write the cheque number.', 'chequeNumber');
}

async function moneyStep(store, ctx, { shift, folio, method, kind, amount, ...more }) {
  const data = {
    Kind: kind, Method: method.id, MethodKind: method.Kind, Amount: stored(amount), Booking: folio.booking.id, Customer: folio.booking.Customer,
    Shift: shift.id, BusinessDate: shift.BusinessDate, PaidAt: nowText(ctx), Seq: nextSeq(folio.allPayments), ...more,
  };
  return create('payment', ctx.id(), data);
}

const typed = (input) => ({ Reference: input.reference, Bank: input.bank, ChequeNumber: input.chequeNumber, Note: input.note });

/** The deposit of a booking that is being made in the same batch. */
export async function depositStep(store, { method: wanted, amount, booking, customer, seq, ...rest }, ctx) {
  const [shift, method] = await Promise.all([openShiftOf(store, ctx), methodOf(store, wanted)]);
  notADeposit(method);
  mustHaveReference(method, rest);
  const folio = { booking: { id: booking, Customer: customer }, allPayments: [] };
  return moneyStep(store, ctx, { shift, folio, method, kind: 'Deposit', amount: positive(amount), Seq: seq, ...typed(rest) });
}

function notADeposit(method) {
  if (['OnCredit', 'FromDeposit'].includes(method.Kind)) fail('A deposit must be money that is received now.', 'method');
}

function changeFor(method, amount, input) {
  const tendered = amountFrom(input.tendered, 'tendered', 'The cash received');
  if (!tendered || method.Kind !== 'Cash') return {};
  if (tendered.cmp(amount) < 0) fail(`${peso(tendered)} is less than the ${peso(amount)} to pay.`, 'tendered');
  return { Tendered: stored(tendered), Change: stored(tendered.sub(amount)) };
}

const open = ['Reserved', 'InHouse', 'CheckedOut', 'Cancelled', 'NoShow'];

export async function takePayment(store, input, ctx) {
  const [shift, method, folio] = await Promise.all([openShiftOf(store, ctx), methodOf(store, input.method), loadFolio(store, input.booking)]);
  if (method.Kind === 'FromDeposit') return useDeposit(store, input, ctx);
  const notes = method.Kind === 'OnCredit' ? await withinLimit(store, input, ctx, folio.booking, positive(input.amount)) : [];
  mustHaveReference(method, input);
  const amount = positive(input.amount);
  const { balance } = owedOn(folio.lines, folio.payments);
  if (amount.cmp(balance) > 0) {
    fail(balance.cmp(0) <= 0 ? 'Nothing is owed on this booking. Take the money as a deposit instead.' : `Only ${peso(balance)} is owed. Take that, and the rest as a deposit.`, 'amount');
  }
  const change = changeFor(method, amount, input);
  const step = await moneyStep(store, ctx, { shift, folio, method, kind: 'Payment', amount, Approval: notes.find(isApproval)?.id, ...change, ...typed(input) });
  return done(ctx, step, folio, { change: change.Change ?? 0, balance: stored(balance.sub(amount)) }, notes);
}

const done = (ctx, step, folio, result, notes = []) => command(ctx, [...notes.filter(isApproval), step, ...notes.filter((n) => !isApproval(n))], { id: step.id, payment: step.id, booking: folio.booking.id, amount: step.data.Amount, ...result });

/** Above the credit limit someone has to approve, and what is owed at the till counts too. Without a limit written down someone approves each time. */
async function withinLimit(store, input, ctx, booking, amount) {
  const customer = await currentCustomer(store, booking.Customer);
  const over = overLimit(customer, (await owedOnAccount(store, customer.id)).owed, amount);
  if (over.cmp(0) <= 0) return [];
  const noLimit = isBlank(customer.CreditLimit);
  const text = noLimit ? `${peso(over)} on account` : `${peso(over)} over the credit limit of ${peso(customer.CreditLimit)}`;
  const who = await approval(store, input, ctx, noLimit ? `This customer has no credit limit yet. ${text}` : `This is ${text}. It`);
  const agreed = who.approve({ action: 'CreditLimit', subject: booking.id, amount: over, reason: input.reason ?? text });
  return [agreed, note(ctx, { action: noLimit ? 'On account without a credit limit' : 'Over the credit limit', ...billOf(booking), detail: text }, { ...who, approval: agreed })];
}

/**
 * Money received later for stays that were charged to an account: { customer, booking, method, amount, tendered, reference }.
 * Without a booking the oldest stay is paid first. Each part takes its own place on the booking, so two people cannot collect the same money.
 */
export async function collectAccount(store, input, ctx) {
  const [shift, method, customer] = await Promise.all([openShiftOf(store, ctx), methodOf(store, input.method), currentCustomer(store, input.customer)]);
  if (['OnCredit', 'FromDeposit'].includes(method.Kind)) fail('Choose how the money is received.', 'method');
  mustHaveReference(method, input);
  const owing = (await stayAccounts(store, { customer: customer.id })).filter((row) => row.owed.cmp(0) > 0 && (!input.booking || row.booking.id === input.booking));
  const owed = sumOf(owing, 'owed');
  if (owed.isZero()) fail(`${nameOf(customer)} owes nothing on account.`, 'customer');
  const amount = isBlank(input.amount) ? owed : positive(input.amount);
  if (amount.cmp(owed) > 0) fail(`Only ${peso(owed)} is owed on account.`, 'amount');
  const { Change = 0 } = changeFor(method, amount, input);
  const steps = [];
  let left = amount;
  for (const { booking, owed: due } of owing) {
    if (left.isZero()) break;
    const part = left.min(due);
    left = left.sub(part);
    const change = left.isZero() ? Change : 0;
    const given = isBlank(input.tendered) || method.Kind !== 'Cash' ? {} : { Tendered: stored(part.add(change)), Change: change };
    steps.push(await moneyStep(store, ctx, { shift, folio: await loadFolio(store, booking.id), method, kind: 'OnAccount', amount: part, ...given, ...typed(input) }));
  }
  return command(ctx, steps, { id: steps[0].id, payments: steps.map((s) => s.id), customer: customer.id, amount: stored(amount), change: Change, left: stored(owed.sub(amount)) });
}

export async function takeDeposit(store, input, ctx) {
  const [shift, method, folio] = await Promise.all([openShiftOf(store, ctx), methodOf(store, input.method), loadFolio(store, input.booking)]);
  if (!open.slice(0, 2).includes(folio.booking.state)) fail('A deposit can be taken only before the guest leaves.', 'booking');
  notADeposit(method);
  mustHaveReference(method, input);
  const amount = positive(input.amount);
  const change = changeFor(method, amount, input);
  const step = await moneyStep(store, ctx, { shift, folio, method, kind: 'Deposit', amount, ...change, ...typed(input) });
  return done(ctx, step, folio, { change: change.Change ?? 0, depositHeld: stored(owedOn(folio.lines, folio.payments).depositHeld.add(amount)) });
}

function withinDeposit(amount, held) {
  if (held.cmp(0) <= 0) fail('No deposit is left on this booking.', 'amount');
  if (amount.cmp(held) > 0) fail(`Only ${peso(held)} of the deposit is left.`, 'amount');
}

export async function useDeposit(store, input, ctx) {
  const [shift, methods, folio] = await Promise.all([openShiftOf(store, ctx), listAll(store, 'payMethod'), loadFolio(store, input.booking)]);
  const { balance, depositHeld } = owedOn(folio.lines, folio.payments);
  if (balance.cmp(0) <= 0) fail('Nothing is owed on this booking.', 'amount');
  const amount = isBlank(input.amount) ? depositHeld.min(balance) : positive(input.amount);
  withinDeposit(amount, depositHeld);
  if (amount.cmp(balance) > 0) fail(`Only ${peso(balance)} is owed.`, 'amount');
  const method = methods.find((m) => m.Kind === 'FromDeposit') ?? { Kind: 'FromDeposit' };
  const step = await moneyStep(store, ctx, { shift, folio, method, kind: 'DepositUse', amount, Note: input.note });
  return done(ctx, step, folio, { balance: stored(balance.sub(amount)), depositHeld: stored(depositHeld.sub(amount)) });
}

export async function returnDeposit(store, input, ctx) {
  const [shift, folio] = await Promise.all([openShiftOf(store, ctx), loadFolio(store, input.booking)]);
  const { depositHeld } = owedOn(folio.lines, folio.payments);
  const amount = isBlank(input.amount) ? depositHeld : positive(input.amount);
  withinDeposit(amount, depositHeld);
  const taken = folio.payments.findLast((p) => p.Kind === 'Deposit');
  const method = await methodOf(store, input.method ?? taken.Method ?? taken.MethodKind);
  notADeposit(method);
  const who = await approval(store, input, ctx, 'Giving back a deposit');
  const reason = String(input.reason ?? input.note ?? '').trim() || 'Deposit given back';
  const agreed = who.approve({ action: 'DepositReturn', subject: folio.booking.id, amount, reason });
  const step = await moneyStep(store, ctx, { shift, folio, method, kind: 'DepositReturn', amount, ...typed(input), Approval: agreed.id, ApprovedBy: who.approver.id, Note: input.reason ?? input.note });
  const kept = note(ctx, { action: 'Deposit given back', ...billOf(folio.booking), detail: `${peso(amount)} by ${method.Name ?? method.Kind}`, reason }, { ...who, approval: agreed });
  return done(ctx, step, folio, { depositHeld: stored(depositHeld.sub(amount)), warnings: await drawerWarnings(store, shift, method, amount) }, [agreed, kept]);
}

const CANNOT_REFUND = {
  Deposit: 'This is a deposit. Return the deposit instead.', DepositReturn: 'This is money already given back.', Refund: 'This is money already given back.',
  OnAccount: 'This was paid on account, not on a bill.',
};

/** Gives money back in the shift that is open now, whichever shift took it. The amount is owed again. */
export async function refundPayment(store, input, ctx) {
  const [shift, paid] = await Promise.all([openShiftOf(store, ctx), getOne(store, 'payment', input.payment, 'Choose the payment.', 'payment')]);
  if (CANNOT_REFUND[paid.Kind]) fail(CANNOT_REFUND[paid.Kind], 'payment');
  if (paid.state !== 'Posted') fail('This payment was voided, so there is nothing to give back.', 'payment');
  const reason = reasonOf(input, 'the refund');
  const [folio, who] = await Promise.all([loadFolio(store, paid.Booking), approval(store, input, ctx, 'A refund')]);
  const left = paid.MethodKind === 'OnCredit' ? leftOf(folio.payments, paid).min(creditLeft(folio.payments)) : leftOf(folio.payments, paid);
  if (left.cmp(0) <= 0) fail('All of this payment was already given back.', 'amount');
  const amount = isBlank(input.amount) ? left : positive(input.amount);
  if (amount.cmp(left) > 0) fail(`Only ${peso(left)} of this payment can still be given back.`, 'amount');
  const method = await methodOf(store, input.method ?? (paid.Kind === 'DepositUse' ? 'Cash' : paid.Method ?? paid.MethodKind));
  if (method.Kind === 'FromDeposit') fail('Choose how the money is given back.', 'method');
  // Credit was never money, so it is taken off what the guest owes and nothing leaves the drawer.
  if ((method.Kind === 'OnCredit') !== (paid.MethodKind === 'OnCredit')) fail('A charge on credit is given back on credit, and money is given back as money.', 'method');
  const agreed = who.approve({ action: 'Refund', subject: folio.booking.id, amount, reason });
  const step = await moneyStep(store, ctx, { shift, folio, method, kind: 'Refund', amount, RefundOf: paid.id, Approval: agreed.id, ApprovedBy: who.approver.id, Reference: input.reference, Note: reason });
  const kept = note(ctx, { action: 'Refund', ...billOf(folio.booking), detail: `${peso(amount)} by ${method.Name ?? method.Kind}, payment ${paid.Number ?? ''}`.trim(), reason }, { ...who, approval: agreed });
  return done(ctx, step, folio, { balance: stored(owedOn(folio.lines, folio.payments).balance.add(amount)), left: stored(left.sub(amount)), warnings: await drawerWarnings(store, shift, method, amount) }, [agreed, kept]);
}

export const leftOf = (payments, paid) => (['Payment', 'DepositUse'].includes(paid.Kind) ? amountFrom(paid.Amount).sub(refundsOf(payments, paid.id)) : ZERO);

/** A mistake is voided while its shift is open. After that the counted cash stands and only a refund is possible. */
export async function voidPayment(store, input, ctx) {
  const payment = await getOne(store, 'payment', input.payment, 'Choose the payment.', 'payment');
  if (payment.state !== 'Posted') fail('This payment was already voided.', 'payment');
  const reason = reasonOf(input, 'voiding this payment');
  const shift = await getOne(store, 'shift', payment.Shift, 'The shift of this payment was not found.', 'payment');
  if (shift.state !== 'Open') fail('The shift that took this payment is closed. Give the money back with a refund instead.', 'payment');
  if (!store.can('transition', 'payment', 'Void')) fail('Only the owner or a supervisor can void a payment. Ask one of them to sign in.', 'payment');
  const folio = payment.Booking ? await loadFolio(store, payment.Booking) : null;
  if (folio) mustStillAddUp(folio, payment);
  const about = folio ? billOf(folio.booking) : { subject: `Payment ${payment.Number ?? ''}`.trim(), id: payment.id };
  const kept = note(ctx, { action: 'Payment voided', ...about, detail: `${peso(payment.Amount)}, payment ${payment.Number ?? ''}`.trim(), reason }, await approval(store, {}, ctx, 'Voiding a payment'));
  return command(ctx, [transition(payment.id, 'Void', { VoidReason: reason, Key: payment.id }), kept], { id: payment.id, payment: payment.id, booking: payment.Booking });
}

function mustStillAddUp({ payments }, payment) {
  if (refundsOf(payments, payment.id).cmp(0) > 0) fail('Part of this payment was given back. Void that refund first.', 'payment');
  if (payment.MethodKind === 'OnCredit' && payment.Kind === 'Payment' && creditLeft(payments).cmp(payment.Amount) < 0) fail('Part of this was already paid by the customer. Void that payment first.', 'payment');
  if (payment.Kind !== 'Deposit') return;
  const { depositHeld } = owedOn([], payments);
  if (depositHeld.cmp(payment.Amount) < 0) fail('This deposit was already used or returned. Void that first.', 'payment');
}
