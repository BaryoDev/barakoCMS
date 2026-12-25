// Money at the till: how a ticket is paid, and what is still owed on a sale.
import {
  ZERO, amountFrom, create, dec, fail, getOne, isBlank, listAll, nowText, peso, stored, sumOf,
} from '../../inventory/commands/common.mjs';

export async function openShiftOf(store, ctx) {
  const text = 'Open a shift first. The till sells only while a shift is open.';
  if (!ctx.shift) fail(text, 'shift');
  const shift = await getOne(store, 'shift', ctx.shift, text, 'shift');
  if (shift.state !== 'Open') fail('This shift is closed. Open a new shift first.', 'shift');
  return shift;
}

/** Not in the list of ways to pay: it is there whenever the business has rooms. */
export const TO_ROOM = Object.freeze({ Name: 'To a room', Kind: 'ToRoom' });
export const methodName = (methods, { Method, MethodKind }) => methods.get(Method)?.Name ?? (MethodKind === TO_ROOM.Kind ? TO_ROOM.Name : MethodKind);

export function methodIn(methods, wanted) {
  if (isBlank(wanted)) fail('Choose how it is paid.', 'method');
  if (wanted === TO_ROOM.Kind) return TO_ROOM;
  return methods.find((m) => m.id === wanted) ?? methods.find((m) => m.Name === wanted) ?? methods.find((m) => m.Kind === wanted) ?? fail('Choose how it is paid.', 'method');
}

/**
 * The payments that cover `due` exactly. Each is { method, amount, tendered, reference, bank, chequeNumber, note }. A payment without an amount takes
 * what is left. Only cash may be more than what is left, and the difference is the change. A charge to a room names the `booking`.
 */
export function settle(methods, payments, due) {
  let left = due;
  const paid = [];
  for (const payment of payments ?? []) {
    const method = methodIn(methods, payment.method);
    if (method.Kind === 'FromDeposit') fail('The till has no deposits to use.', 'method');
    if (method.NeedsReference && isBlank(String(payment.reference ?? '').trim())) fail(`Write the reference number of the ${method.Name} payment.`, 'reference');
    const isCash = method.Kind === 'Cash';
    const given = isCash ? amountFrom(payment.tendered ?? payment.amount, 'tendered', 'The cash received') : null;
    let amount = amountFrom(payment.amount) ?? (given && given.cmp(left) < 0 ? given : left);
    if (isCash && amount.cmp(left) > 0) amount = left;
    if (amount.cmp(left) > 0) fail(`Only ${peso(left)} is left to pay. Only cash can be more than that.`, 'amount');
    if (given && given.cmp(amount) < 0) fail(`${peso(given)} is less than the ${peso(amount)} to pay in cash.`, 'tendered');
    if (amount.isZero()) continue;
    if (amount.cmp(0) < 0) fail('An amount must be more than zero.', 'amount');
    paid.push({ method, amount, change: given ? given.sub(amount) : ZERO, given, payment });
    left = left.sub(amount);
  }
  if (!left.isZero()) fail(`${peso(left)} is still to be paid.`, 'amount');
  return paid;
}

const typed = ({ reference, bank, chequeNumber, note }) => ({ Reference: reference, Bank: bank, ChequeNumber: chequeNumber, Note: note });

export function paymentStep(ctx, shift, { kind, method, amount, sale, customer, seq, given, change, payment = {}, refundOf, approval }) {
  return create('payment', ctx.id(), {
    Kind: kind, Method: method.id, MethodKind: method.Kind, Amount: stored(amount), Sale: sale, Customer: customer, Shift: shift.id, BusinessDate: shift.BusinessDate,
    PaidAt: nowText(ctx), Seq: seq, RefundOf: refundOf, Approval: approval, ToBill: method.Kind === TO_ROOM.Kind ? payment.booking : undefined, ...typed(payment), ...(given && { Tendered: stored(given), Change: stored(change) }),
  });
}

/**
 * Gives `amount` back against the payments it came from, one refund for each, because a payment can never be refunded twice.
 * `sources` are the payments still to draw on, with `left`, and they are used up as this goes. `approve(amount)` gives the id of the approval of each.
 */
export function refundSteps(ctx, shift, sources, { kind = 'Refund', method, amount, sale, customer, seq, payment, approve }) {
  const steps = [];
  let left = amount;
  for (const source of sources) {
    const part = source.left.cmp(left) < 0 ? source.left : left;
    if (part.cmp(0) <= 0) continue;
    source.left = source.left.sub(part);
    left = left.sub(part);
    steps.push(paymentStep(ctx, shift, { kind, method, amount: part, sale, customer, seq: seq + steps.length, payment, refundOf: source.id, approval: approve(part) }));
  }
  if (!left.isZero()) fail(`Only ${peso(amount.sub(left))} was received and can be given back.`, 'amount');
  return steps;
}

export const isMoneyBack = (payment) => ['Refund', 'DepositReturn'].includes(payment.Kind);

/** What can still be given back of each posted payment of a sale and its returns. */
export function refundable({ payments, returns }) {
  const refunds = [...payments, ...returns.flatMap((row) => row.payments)].filter((p) => p.state === 'Posted' && isMoneyBack(p));
  return payments.filter((p) => p.state === 'Posted' && !isMoneyBack(p)).map((p) => ({ ...p, left: dec(p.Amount).sub(sumOf(refunds.filter((r) => r.RefundOf === p.id), 'Amount')) }));
}

/** The till payments of a ticket, numbered from `seq`. */
export function tenderSteps(ctx, shift, paid, { sale, customer, seq }) {
  return paid.map((one, index) => paymentStep(ctx, shift, { ...one, sale, customer, seq: seq + index, kind: one.method.Kind === 'OnCredit' ? 'OnAccount' : 'Payment' }));
}

/** Money received less money given back. A sale on account is not money, neither is taking goods off an account, nor the use of a deposit that is already counted. */
export const moneyIn = (payments) => sumOf(payments.filter((p) => p.state === 'Posted' && !['OnCredit', 'FromDeposit'].includes(p.MethodKind)), (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : p.Amount));

/**
 * A sale with everything that belongs to it, its returns included: { sale, lines, payments, returns: [{ sale, lines, payments }] }.
 */
export async function loadSale(store, id) {
  const sale = await getOne(store, 'sale', id, 'Choose the sale.', 'sale');
  const own = await partsOf(store, id);
  const returns = sale.Kind === 'Return' ? [] : (await listAll(store, 'sale', { where: { ReturnOf: id } })).filter((row) => row.state === 'Completed');
  return { sale, ...own, returns: await Promise.all(returns.map(async (row) => ({ sale: row, ...(await partsOf(store, row.id)) }))) };
}

async function partsOf(store, id) {
  const [lines, payments] = await Promise.all([listAll(store, 'saleLine', { where: { Sale: id } }), listAll(store, 'payment', { where: { Sale: id } })]);
  return { lines: lines.sort((a, b) => (a.LineNo ?? 0) - (b.LineNo ?? 0)), payments: payments.sort((a, b) => (a.Seq ?? 0) - (b.Seq ?? 0)) };
}

/**
 * Where a sale stands at the end of `date`. Money on goods not yet released is a deposit the shop holds; after that, what was sold less
 * what was received is what the customer owes. Every report of receivables and the books use this one rule.
 */
export function positionOf({ sale, lines, payments, returns }, date = '9999-12-31') {
  const upTo = (rows) => rows.filter((row) => row.BusinessDate <= date);
  const money = moneyIn(upTo(payments)).add(sumOf(returns, (row) => moneyIn(upTo(row.payments))));
  const goods = sumOf(upTo(lines), 'LineTotal').add(sumOf(returns, (row) => sumOf(upTo(row.lines), 'LineTotal')));
  if (sale.state === 'Voided') return { goods: ZERO, money: ZERO, deposit: ZERO, owed: ZERO };
  const released = ['Completed', 'Returned'].includes(sale.state) && sale.BusinessDate <= date;
  return released ? { goods, money, deposit: ZERO, owed: goods.sub(money) } : { goods: ZERO, money, deposit: money, owed: ZERO };
}

/** Completed sales with a part on account, with what is still owed on each. */
export async function openAccounts(store, { customer, date } = {}) {
  const credits = await listAll(store, 'payment', { where: { Kind: 'OnAccount', ...(customer && { Customer: customer }) }, state: 'Posted' });
  const ids = [...new Set(credits.map((row) => row.Sale).filter(Boolean))];
  const sales = await Promise.all(ids.map((id) => loadSale(store, id)));
  const rows = sales.filter(({ sale }) => sale.Kind !== 'Return').map((loaded) => ({ ...loaded, ...positionOf(loaded, date) })).filter((row) => !row.owed.isZero());
  rows.sort((a, b) => ((a.sale.DueDate ?? '') + a.sale.Number < (b.sale.DueDate ?? '') + b.sale.Number ? -1 : 1));
  return Object.assign(rows, { capped: credits.capped });
}

/** What a customer may still buy on account, or null while no limit is set. It is below zero when more is owed than the limit. */
export const creditLeft = (customer, owed) => (isBlank(customer.CreditLimit) ? null : dec(customer.CreditLimit).sub(owed));

/**
 * How much of `more` needs an approval, { amount, text }, or null: what goes over the limit, or all of it while there is no limit.
 * Over a limit it is refused outright where the shop does not allow it.
 */
export function withinCredit({ settings, customer, owed, more }) {
  const left = creditLeft(customer, owed);
  if (!left) return { amount: more, text: `This customer has no credit limit yet, and buys for ${peso(more)} on account.` };
  const over = more.sub(left);
  if (over.cmp(0) <= 0) return null;
  const text = `This is ${peso(over)} over the credit limit of ${peso(customer.CreditLimit)}.`;
  if (settings.OverCredit !== 'Approve') fail(text, 'method');
  return { amount: over, text };
}
