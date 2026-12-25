// What happens to a sale later: goods brought back, and money collected on an account. Both are new entries on the day they happen; the sale stays as it was.
import {
  STEP_LIMIT, ZERO, amountFrom, command, create, dec, fail, isBlank, itemsFor, listAll, nowText, orZero, peso, qtyFrom, reasonOf, shareOf, stored, sumOf, transition, unitFor,
} from '../../inventory/commands/common.mjs';
import { approvalFor } from '../../shared/approval.mjs';
import { drawerWarnings } from '../../shared/drawer.mjs';
import { TURN_STEPS } from '../../shared/turns.mjs';
import { bringIn, openLevels } from '../../inventory/commands/stock.mjs';
import { TO_ROOM, loadSale, methodIn, paymentStep, positionOf, refundSteps, refundable, settle } from './money.mjs';
import { openAccounts, standings } from '../open-accounts.mjs';
import { discountOf } from './pricing.mjs';
import { billSteps, stillOnBill } from './room-charge.mjs';
import { letGo } from './set-aside.mjs';
import { TOO_MANY, atTill } from './sell.mjs';

/**
 * { sale, reason, approvedBy, lines: [{ line, qty, damaged }] or 'all', refunds: [{ method, amount, reference }] }.
 * Goods come back at the cost they left with; damaged goods do not go back on the shelf. What the customer still owes on this sale is taken off
 * first, then what is on the bill of a guest who is still staying, and only the rest is given back in money.
 */
export async function returnGoods(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  const loaded = await loadSale(store, input.sale);
  const { sale } = loaded;
  if (sale.Kind === 'Return' || sale.state !== 'Completed') fail('Only a finished sale can have goods returned.', 'sale');
  const reason = reasonOf(input, 'this return');
  const { approve } = await approvalFor(store, input, at, 'A return');
  const chosen = chooseLines(loaded, input.lines);
  const items = await itemsFor(store, chosen.map(({ line }) => line.Item));
  const levels = await openLevels(store, chosen.filter(({ line }) => line.Level).map(({ line }) => ({ item: items.get(line.Item), location: line.Location })));

  const id = at.id();
  const head = create('sale', id, {
    Key: id, Kind: 'Return', ReturnOf: sale.id, Customer: sale.Customer, CustomerName: sale.CustomerName, Shift: shift.id, Cashier: input.cashier ?? shift.Cashier, Location: sale.Location,
    BusinessDate: shift.BusinessDate, OpenedAt: nowText(at), Reason: reason,
  });
  const made = chosen.map((one, index) => ({ ...one, data: returnedLine(at, id, index + 1, one) }));
  const total = sumOf(made, ({ data }) => store.preview('saleLine', data).LineTotal).neg();
  const agreed = approve({ action: 'Return', subject: sale.id, amount: total, reason });
  head.data.Approval = agreed.id;
  const money = await giveBack(store, at, shift, loaded, { id, total, refunds: input.refunds, approve: (amount) => approve({ action: 'Refund', subject: id, amount, reason }) });
  const lines = made.flatMap(({ line, data, qty, before, damaged }) => {
    const step = create('saleLine', at.id(), data);
    if (!line.Level || damaged) return [step];
    return bringIn(levels, items.get(line.Item), line.Location, qty.mul(line.Factor), shareOf(orZero(line.StockValue).neg(), line.Qty, before, qty), step);
  });
  const finish = transition(id, 'Complete', { Total: stored(total.neg()), CompletedAt: nowText(at), Tenders: money.steps.length, Shift: shift.id, Cashier: input.cashier ?? shift.Cashier, BusinessDate: shift.BusinessDate });
  const all = loaded.lines.every((line) => made.filter((one) => one.line.id === line.id).reduce((left, one) => left.sub(one.qty), leftOf(loaded, line)).isZero());
  const steps = [agreed, ...money.approvals, head, ...await basicGoodsBack(store, at, sale, id, made), ...money.steps, ...billSteps(at, shift, money.steps, id), ...lines, finish, ...(all ? [transition(sale.id, 'MarkReturned')] : [])];
  return command(at, steps, { id, sale: id, total: stored(total), refunded: stored(money.refunded), offAccount: stored(money.offAccount), offBill: stored(money.offBill), warnings: [...levels.warnings, ...await cashWarnings(store, shift, money.steps)] }, TOO_MANY);
}

const returnedOf = ({ returns }, line) => sumOf(returns.flatMap((row) => row.lines).filter((back) => back.ReturnOf === line.id), 'Qty').neg();
export const leftOf = (loaded, line) => dec(line.Qty).sub(returnedOf(loaded, line));

function chooseLines(loaded, wanted) {
  const asked = wanted === 'all' ? loaded.lines.map((line) => ({ line: line.id })).filter(({ line }) => !leftOf(loaded, loaded.lines.find((l) => l.id === line)).isZero()) : wanted;
  if (!asked?.length) fail('Choose what is returned.', 'lines');
  const seen = new Set();
  return asked.map(({ line: id, qty: many, damaged = false }) => {
    const line = loaded.lines.find((one) => one.id === id) ?? fail('That line is not on this sale.', 'lines');
    if (seen.has(id)) fail('A line is on the list twice.', 'lines');
    seen.add(id);
    const left = leftOf(loaded, line);
    const qty = isBlank(many) ? left : qtyFrom(many);
    if (qty.cmp(left) > 0) fail(`Only ${left.toString()} of ${line.Description} can still be returned.`, 'qty');
    return { line, qty, before: dec(line.Qty).sub(left), damaged };
  });
}

/** The line that takes back part of a sold line: its share of what was paid, with the VAT that was in it and the discount that was given. */
function returnedLine(at, sale, number, { line, qty, before, damaged }) {
  const part = (amount) => stored(shareOf(amount, line.Qty, before, qty).neg());
  return {
    Sale: sale, LineNo: number, ReturnOf: line.id, Item: line.Item, Description: line.Description, Category: line.Category, Unit: line.Unit, Factor: line.Factor, Location: line.Location,
    BusinessDate: at.businessDate, VatClass: line.VatClass, Qty: qty.neg().toNumber(), VatBack: part(line.VatAmount), ExemptBack: part(line.ExemptSales), UnitPrice: unitFor(shareOf(line.LineTotal, line.Qty, before, qty), qty), PriceIncludesVat: true,
    VatRate: line.RemovesVat ? 0 : line.VatRate, DiscountKind: line.DiscountKind, DiscountIds: line.DiscountIds, DiscountNames: line.DiscountNames,
    DiscountBack: stored(shareOf(discountOf(line), line.Qty, before, qty)), UnitCost: damaged ? 0 : line.UnitCost,
  };
}

async function giveBack(store, at, shift, loaded, { id, total, refunds, approve }) {
  const methods = await listAll(store, 'payMethod');
  const sources = refundable(loaded);
  const account = sources.filter((p) => p.Kind === 'OnAccount');
  const owed = positionOf(loaded).owed;
  const offAccount = account.length === 0 || owed.cmp(0) <= 0 ? ZERO : (owed.cmp(total) < 0 ? owed : total);
  const onBill = await stillOnBill(store, sources);
  const offBill = sumOf(onBill, 'left').min(total.sub(offAccount));
  const refunded = total.sub(offAccount).sub(offBill);
  const approvals = [];
  const to = { sale: id, customer: loaded.sale.Customer, approve: keptIn(approvals, approve) };
  const steps = offAccount.isZero() ? [] : refundSteps(at, shift, account, { ...to, method: methodIn(methods, 'OnCredit'), amount: offAccount, seq: 1 });
  if (!offBill.isZero()) steps.push(...refundSteps(at, shift, onBill, { ...to, method: TO_ROOM, amount: offBill, payment: { booking: onBill[0].ToBill, reference: onBill[0].Reference }, seq: steps.length + 1 }));
  if (!refunded.isZero()) {
    if (!refunds?.length) fail(`Choose how ${peso(refunded)} is given back.`, 'method');
    const money = sources.filter((p) => p.Kind !== 'OnAccount' && !onBill.includes(p));
    for (const { method, amount, payment } of settle(methods, refunds, refunded)) {
      if (method.Kind === 'OnCredit') fail('Nothing more is owed on this sale. Give the money back.', 'method');
      if (method === TO_ROOM) fail('The guest has left. Give the money back.', 'method');
      steps.push(...refundSteps(at, shift, money, { ...to, method, amount, payment, seq: steps.length + 1 }));
    }
  }
  return { steps, approvals, refunded, offAccount, offBill };
}

const keptIn = (approvals, approve) => (amount) => {
  approvals.push(approve(amount));
  return approvals.at(-1).id;
};

/** Basic goods brought back in no longer count for the weekly amount. */
async function basicGoodsBack(store, at, sale, id, made) {
  const amount = sumOf(made, ({ line, qty, before }) => shareOf(line.BasicCovered, line.Qty, before, qty));
  if (amount.isZero()) return [];
  const [use] = await listAll(store, 'basicGoodsUse', { where: { Sale: sale.id }, state: 'Counted' });
  return use ? [create('basicGoodsUse', at.id(), { Sale: id, IdNumber: use.IdNumber, Week: use.Week, Amount: stored(amount.neg()) })] : [];
}

/** { sale, reason, approvedBy, refunds: [{ method, amount }] }. Every deposit is given back. */
export async function cancelLayaway(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  const loaded = await loadSale(store, input.sale);
  const { sale, payments } = loaded;
  if (sale.Kind !== 'Layaway' || sale.state !== 'Open') fail('This is not an open layaway.', 'sale');
  const held = positionOf(loaded).deposit;
  const approvals = [];
  const steps = [];
  const reason = reasonOf(input, 'cancelling the layaway');
  const last = payments.reduce((top, p) => Math.max(top, p.Seq ?? 0), 0);
  if (!held.isZero()) {
    const { approve } = await approvalFor(store, input, at, 'Giving a deposit back');
    const agreed = keptIn(approvals, (amount) => approve({ action: 'DepositReturn', subject: sale.id, amount, reason }));
    if (!input.refunds?.length) fail(`Choose how the deposit of ${peso(held)} is given back.`, 'method');
    const sources = refundable(loaded);
    for (const { method, amount, payment } of settle(await listAll(store, 'payMethod'), input.refunds, held)) {
      if (['OnCredit', 'ToRoom'].includes(method.Kind)) fail('A deposit is given back in money.', 'method');
      steps.push(...refundSteps(at, shift, sources, { kind: 'DepositReturn', sale: sale.id, customer: sale.Customer, approve: agreed, method, amount, payment, seq: last + steps.length + 1 }));
    }
  }
  return command(at, [...approvals, ...steps, transition(sale.id, 'Cancel', { EndReason: reason }), ...await letGo(store, sale.id)], { id: sale.id, refunded: stored(held), warnings: await cashWarnings(store, shift, steps) });
}

/** Cash may go back to somebody who paid in another way. When the drawer never held that much, the cashier is told. */
async function cashWarnings(store, shift, steps) {
  const cash = sumOf(steps.map((step) => step.data).filter((payment) => payment.MethodKind === 'Cash'), 'Amount');
  return cash.isZero() ? [] : drawerWarnings(store, shift, { Kind: 'Cash' }, cash);
}

const isOwed = (row) => row.owed.cmp(0) > 0;
/** Every sale takes its own turn, three steps, beside the payment on it. */
const AT_ONCE = Math.floor(STEP_LIMIT / (TURN_STEPS + 1));

/** The sales with something owed that this money can go to, oldest first, and the ids of those that were not looked at because one save does not hold them. */
async function toCollect(store, input, wanted) {
  if (!input.sale && !input.sales) {
    if (!input.customer) fail('Choose who is paying.', 'customer');
    return { open: (await openAccounts(store, { customer: input.customer })).filter(isOwed), later: [] };
  }
  const later = [...(input.sales ?? [input.sale])];
  const open = [];
  const isCovered = () => wanted && sumOf(open, 'owed').cmp(wanted) >= 0;
  while (later.length > 0 && open.length < AT_ONCE && !isCovered()) {
    const found = await standings(store, later.splice(0, AT_ONCE - open.length), { customer: input.customer });
    open.push(...found.filter((one) => one.sale.Kind !== 'Return' && isOwed(one)));
  }
  return { open, later };
}

/**
 * Money received later: { customer or sale, method, amount, tendered, reference }. Without a sale it pays the oldest first. Two tills cannot collect the
 * same money twice: both would take the same place on the sale, and the server gives a place only once.
 * With inParts it takes as much as one save holds. `rest` is then what is still to be taken, with next: { sales } for the save after it (see in-parts.mjs).
 * That one looks at no other sales, so it does not say what is `left` of all of them.
 */
export async function collect(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  const asked = amountFrom(input.amount);
  const { open, later } = await toCollect(store, input, asked);
  const owed = sumOf(open, 'owed');
  if (owed.isZero()) fail('Nothing is owed.', 'customer');
  const wanted = asked ?? owed;
  if (wanted.cmp(owed) > 0 && later.length === 0) fail(`Only ${peso(owed)} is owed.`, 'amount');
  const [paid] = settle(await listAll(store, 'payMethod'), [{ ...input, amount: wanted.toNumber() }], wanted);
  if (['OnCredit', 'ToRoom'].includes(paid.method.Kind)) fail('Choose how the money was received.', 'method');
  const steps = [];
  const now = input.inParts ? open.slice(0, AT_ONCE) : open;
  let left = wanted;
  for (const row of now) {
    const amount = row.owed.cmp(left) < 0 ? row.owed : left;
    if (amount.isZero()) break;
    left = left.sub(amount);
    const last = left.isZero();
    const seq = row.payments.reduce((top, p) => Math.max(top, p.Seq ?? 0), 0) + 1;
    steps.push(paymentStep(at, shift, {
      kind: 'Payment', method: paid.method, amount, sale: row.sale.id, customer: row.sale.Customer, seq, payment: input, given: paid.given && (last ? amount.add(paid.change) : amount), change: last ? paid.change : ZERO,
    }));
  }
  const taken = wanted.sub(left);
  return command(at, steps, {
    id: steps[0].id, payments: steps.map((step) => step.id), paid: now.slice(0, steps.length).map(({ sale }) => sale.Number), amount: stored(taken), change: left.isZero() ? stored(paid.change) : 0, left: input.sales ? null : stored(owed.sub(taken)),
    rest: stored(left), next: { sales: [...open.slice(steps.length).map(({ sale }) => sale.id), ...later] },
  });
}
