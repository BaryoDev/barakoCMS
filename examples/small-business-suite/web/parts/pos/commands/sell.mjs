// Selling. A sale is one batch: the ticket, its payments, its lines with their stock, and the step that completes it. The server refuses to complete a
// sale whose payments do not add up to its lines, so a half-paid or half-saved sale cannot exist.
import { countOf } from '../../../engine/whole.mjs';
import {
  STEP_LIMIT, ZERO, command, create, dueAfter, fail, getOne, isBlank, isDay, listAll, nowText, orZero, reasonOf, stored, sumOf, transition,
} from '../../inventory/commands/common.mjs';
import { bringIn, openLevels, placeFor, takeOut } from '../../inventory/commands/stock.mjs';
import { moveStep } from '../../inventory/commands/moves.mjs';
import { approvalFor } from '../../shared/approval.mjs';
import { owedOnAccount } from '../../shared/credit.mjs';
import { loadSale, openShiftOf, positionOf, settle, tenderSteps, withinCredit } from './money.mjs';
import { agreedCut, mayAgree } from './agreed.mjs';
import { billSteps, checkRoom, offTheBill } from './room-charge.mjs';
import { priceTicket, shopSettings } from './pricing.mjs';
import { heedLayaways, letGo, letGoOfEnded, putAside } from './set-aside.mjs';

export const TOO_MANY = 'This ticket has too many lines to save at once. Finish it as two tickets.';

/** A till command works on the day of its shift: a sale at 1 AM belongs to the shift that made it. */
export async function atTill(store, ctx) {
  const shift = await openShiftOf(store, ctx);
  return { shift, at: { ...ctx, businessDate: shift.BusinessDate, id: () => ctx.id() } };
}

const newSale = (at, shift, input, more) => create('sale', more.Key, {
  Customer: input.customer, CustomerName: input.customerName, Shift: shift.id, Cashier: input.cashier ?? shift.Cashier, BusinessDate: shift.BusinessDate, OpenedAt: nowText(at), Note: input.note, ...deliveryOf(input), ...more,
});

/** Where the goods go, for a sale the shop delivers: { to, on, note }, or null when it is not delivered after all. The goods leave the stock when the sale is saved, like any other. */
function deliveryOf({ delivery, customer }) {
  if (!delivery) return {};
  if (isBlank(customer)) fail('Choose the customer these goods are delivered to.', 'customer');
  if (isBlank(String(delivery.to ?? '').trim())) fail('Write the address to deliver to.', 'deliverTo');
  if (!isBlank(delivery.on) && !isDay(delivery.on)) fail('Choose the day of the delivery.', 'deliverOn');
  return { DeliverTo: String(delivery.to).trim(), DeliverOn: delivery.on || undefined, DeliveryNote: String(delivery.note ?? '').trim() || undefined };
}

/**
 * What a parked ticket or a layaway remembers, so it can be sold later at the price first given. The server takes an older price only when the ticket
 * promised it, which `Promised` says, and a discount only with the approval kept here.
 */
function remembered(input, priced, agreed) {
  const lines = input.lines.map((line, index) => {
    const { UnitPrice, ListPrice, Qty, Factor } = priced.lines[index].data;
    return { ...line, price: UnitPrice, keptPrice: ListPrice, pieces: orZero(Qty).mul(Factor).toNumber() };
  });
  const promised = priced.lines.map(({ data }) => data).filter((data) => !isBlank(data.ListPrice)).map(({ Item, Unit, ListPrice }) => ({ Item, Unit, Price: ListPrice, As: `${Item}|${Unit}|${ListPrice}` }));
  const kept = { lines, discount: input.discount ?? null, approval: agreed.id ? { id: agreed.id, by: agreed.by, amount: agreed.amount } : null, total: stored(priced.total), was: input.was };
  return { Basket: JSON.parse(JSON.stringify(kept)), Promised: promised.length > 0 ? promised : undefined };
}

/**
 * { lines, discount, approvedBy, approval, id, customer, customerName, cashier, location, dueDate, note, delivery: { to, on, note },
 *   payments: [{ method, amount, tendered, reference, bank, chequeNumber, booking }] }. The method 'ToRoom' charges the bill of that booking.
 * `ticket` is the id of a parked ticket to finish. Its own lines are used unless new ones are given. `approval` is one given earlier for this sale, whose
 * id is then in `id` or `ticket`; without it `approvedBy` approves now.
 */
export async function sell(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  if (!input.ticket) return complete(store, at, shift, input, { id: input.id ?? at.id() });
  const ticket = await getOne(store, 'sale', input.ticket, 'Choose the ticket.', 'ticket');
  if (ticket.state !== 'Open' || ticket.Kind !== 'Sale') fail('This ticket is already finished.', 'ticket');
  if (input.delivery === null && ticket.DeliverTo) fail('This ticket was held for a delivery. Drop it, and sell the goods as a new sale.', 'delivery');
  const kept = ticket.Basket ?? {};
  const whole = { customer: ticket.Customer, customerName: ticket.CustomerName, ...input, lines: input.lines ?? kept.lines, discount: input.discount ?? kept.discount, approval: input.approval ?? kept.approval?.id };
  return complete(store, at, shift, whole, { id: ticket.id, saved: ticket });
}

/** The ids a sale had before: one that is held again, or finished as a new sale, gets a new id, and what was noted about it is under the old ones. */
export const idsUntil = (ticket) => [...(ticket.Basket?.was ?? []), ticket.id];
const basketOf = (input, priced) => (input.was ? { Basket: { lines: input.lines.map(({ item, qty }) => ({ item, qty })), total: stored(priced.total), was: input.was } } : {});

/** Finishes a ticket. `before` is what was already paid on it, and `seq` the place of the next payment. */
async function complete(store, at, shift, input, { id, saved = null, before = ZERO, seq = 1 }) {
  const priced = await priceTicket(store, input, at);
  const settings = await shopSettings(store);
  const stocked = priced.lines.filter(({ item }) => item.TrackStock);
  const place = stocked.length > 0 ? await placeFor(store, input.location ?? settings.Location) : null;
  const levels = await openLevels(store, stocked.map(({ item }) => ({ item, location: place.id })));
  const due = priced.total.sub(before);
  if (due.cmp(0) < 0) fail('The deposits are more than these goods come to. Give the difference back first.', 'amount');
  const paid = settle(await listAll(store, 'payMethod'), input.payments, due);
  await checkRoom(store, paid);
  const credit = sumOf(paid.filter(({ method }) => method.Kind === 'OnCredit'), 'amount');
  const { over, ...account } = credit.isZero() ? {} : await onAccount(store, at, settings, input, credit);
  const agreed = await agreedCut(store, input, at, { sale: id, priced });
  const more = over ? [await creditApproval(store, input, at, { sale: id, ...over })] : [];
  await heedLayaways(store, { stocked, place, settings, levels, except: id });
  const gone = levels.refuses ? await letGoOfEnded(store, stocked.map(({ item }) => item), place) : [];

  const head = saved ? [] : [newSale(at, shift, input, { Key: id, Kind: 'Sale', Location: place?.id, ...basketOf(input, priced) })];
  const use = priced.basic ? [create('basicGoodsUse', at.id(), { Sale: id, IdNumber: priced.basic.id, Week: priced.basic.week, Amount: stored(priced.basic.amount) })] : [];
  const tenders = tenderSteps(at, shift, paid, { sale: id, customer: input.customer, seq });
  const lines = priced.lines.flatMap(({ data, item }, index) => {
    const step = create('saleLine', at.id(), { ...agreed.on(priced.lines[index]), Sale: id, LineNo: index + 1, Location: item.TrackStock ? place.id : undefined });
    return item.TrackStock ? takeOut(levels, item, place.id, orZero(data.Qty).mul(data.Factor), step) : [step];
  });
  const finish = transition(id, 'Complete', {
    Total: stored(priced.total), CompletedAt: nowText(at), Tenders: seq - 1 + tenders.length, Shift: shift.id, Cashier: input.cashier ?? shift.Cashier, BusinessDate: shift.BusinessDate,
    ...account, Customer: input.customer, CustomerName: input.customerName, Approval: more[0]?.id, ...(saved && deliveryOf(input)),
  });
  const result = { id, sale: id, total: stored(priced.total), change: stored(sumOf(paid, 'change')), onAccount: stored(credit), approval: agreed.id ? { id: agreed.id, by: agreed.by } : null, warnings: [...priced.warnings, ...levels.warnings] };
  return command(at, [...gone, ...agreed.steps, ...more, ...head, ...use, ...tenders, ...billSteps(at, shift, tenders, id), ...lines, finish], result, TOO_MANY);
}

/** What a sale on account keeps besides its payment. The place makes two sales at the same moment collide, so the limit is checked one sale at a time. */
async function onAccount(store, at, settings, input, credit) {
  if (isBlank(input.customer)) fail('Choose the customer who will pay later.', 'customer');
  const customer = await getOne(store, 'customer', input.customer, 'Choose the customer who will pay later.', 'customer');
  if (customer.state === 'Merged') fail('This customer was joined with another one. Choose the other one.', 'customer');
  const { owed } = await owedOnAccount(store, customer.id);
  const over = withinCredit({ settings, customer, owed, more: credit });
  const before = await countOf(store, 'payment', { Kind: 'OnAccount', Customer: customer.id });
  return { DueDate: input.dueDate ?? dueAfter(at, customer.DaysToPay ?? settings.CreditDays), CreditSeq: before + 1, over };
}

/** Nobody typed that this sale needs an approval, so an owner at the till is told as well, and has to say yes by name. */
async function creditApproval(store, input, at, { sale, amount, text }) {
  if (isBlank(input.approvedBy)) fail(`${text} It needs the approval of the owner or a supervisor.`, 'approvedBy');
  const { approve } = await approvalFor(store, input, at, `${text} It`);
  return approve({ action: 'Credit', subject: sale, amount, reason: text });
}

/** Puts a ticket aside: { lines, discount, label, customer, ticket }. Parking a ticket again replaces the one it came from. */
export async function parkTicket(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  if (isBlank(input.label)) fail('Write a name or number to find this ticket by.', 'label');
  const before = input.ticket ? await parked(store, input.ticket) : null;
  const today = before ? { ...input, was: idsUntil(before), lines: input.lines.map(({ keptPrice, ...line }) => line) } : input;
  const priced = await priceTicket(store, today, at);
  const id = input.id ?? at.id();
  // The one who agreed may be gone by now. Then the ticket waits without an approval, and is not sold before it has one.
  const agreed = await mayAgree(store, input, { sale: id, priced }) ? await agreedCut(store, input, at, { sale: id, priced }) : { steps: [] };
  const old = before ? [transition(before.id, 'Cancel', { EndReason: 'Parked again.' })] : [];
  return command(at, [...agreed.steps, ...old, newSale(at, shift, input, { Key: id, Kind: 'Sale', Label: String(input.label).trim(), ...remembered(today, priced, agreed) })], { id, total: stored(priced.total), warnings: priced.warnings });
}

async function parked(store, id) {
  const ticket = await getOne(store, 'sale', id, 'Choose the ticket.', 'ticket');
  if (ticket.state !== 'Open' || ticket.Kind !== 'Sale') fail('This ticket is already finished.', 'ticket');
  return ticket;
}

export async function dropTicket(store, input, ctx) {
  const ticket = await parked(store, input.ticket);
  return command(ctx, [transition(ticket.id, 'Cancel', { EndReason: reasonOf(input, 'dropping this ticket') })], { id: ticket.id });
}

// Layaway: the goods stay in the shop until they are paid.

/** { customer, lines, discount, approvedBy, approval, id, pickUpBy, note, deposit: { method, amount, reference } }. */
export async function startLayaway(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  await getOne(store, 'customer', input.customer, 'Choose the customer who is reserving these goods.', 'customer');
  const priced = await priceTicket(store, input, at);
  const id = input.id ?? at.id();
  const agreed = await agreedCut(store, input, at, { sale: id, priced });
  const settings = await shopSettings(store);
  const location = input.location ?? settings.Location;
  mustFitLater(priced.lines);
  const aside = await putAside(store, at, settings, { lines: priced.lines, location, sale: id });
  const head = newSale(at, shift, input, { Key: id, Kind: 'Layaway', PickUpBy: input.pickUpBy, Location: location, ...remembered(input, priced, agreed) });
  const deposit = await depositSteps(store, at, shift, input.deposit, { sale: id, customer: input.customer, seq: 1, left: priced.total });
  return command(at, [...agreed.steps, head, ...aside.steps, ...deposit.steps], { id, sale: id, total: stored(priced.total), left: stored(priced.total.sub(deposit.amount)), change: deposit.change, warnings: [...priced.warnings, ...aside.warnings] }, TOO_MANY);
}

/** A layaway is handed over in one step too, and by then it cannot be split any more. */
function mustFitLater(lines) {
  const steps = lines.reduce((sum, { item }) => sum + (item.TrackStock ? 4 : 1), 15);
  if (steps > STEP_LIMIT) fail('This is too much for one layaway. Start two.', 'lines');
}

async function depositSteps(store, at, shift, deposit, { sale, customer, seq, left }) {
  if (!deposit) return { steps: [], amount: ZERO, change: 0 };
  const amount = orZero(deposit.amount);
  if (amount.cmp(0) <= 0) fail('Write the amount of the deposit.', 'amount');
  if (amount.cmp(left) > 0) fail(`Only ${stored(left).toFixed(2)} is left to pay.`, 'amount');
  const paid = settle(await listAll(store, 'payMethod'), [deposit], amount);
  if (['OnCredit', 'ToRoom'].includes(paid[0].method.Kind)) fail('A deposit is money received now.', 'method');
  const steps = tenderSteps(at, shift, paid, { sale, customer, seq }).map((step) => ({ ...step, data: { ...step.data, Kind: 'Deposit' } }));
  return { steps, amount, change: stored(paid[0].change) };
}

async function openLayaway(store, input) {
  const loaded = await loadSale(store, input.sale);
  if (loaded.sale.Kind !== 'Layaway' || loaded.sale.state !== 'Open') fail('This is not an open layaway.', 'sale');
  const seq = loaded.payments.reduce((top, p) => Math.max(top, p.Seq ?? 0), 0) + 1;
  const held = positionOf(loaded).deposit;
  return { ...loaded, seq, held, left: orZero(loaded.sale.Basket.total).sub(held) };
}

/** { sale, method, amount, tendered, reference }. */
export async function addLayawayDeposit(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  const { sale, seq, left } = await openLayaway(store, input);
  const made = await depositSteps(store, at, shift, input, { sale: sale.id, customer: sale.Customer, seq, left });
  return command(at, made.steps, { id: sale.id, left: stored(left.sub(made.amount)), change: made.change });
}

/** { sale, payments, approvedBy, dueDate }. The goods leave at the price first given, the rest is paid, and the deposits count as payment. */
export async function releaseLayaway(store, input, ctx) {
  const { shift, at } = await atTill(store, ctx);
  const { sale, held, seq } = await openLayaway(store, input);
  const whole = { customer: sale.Customer, customerName: sale.CustomerName, location: sale.Location, ...sale.Basket, approval: input.approvedBy ? undefined : sale.Basket.approval?.id, approvedBy: input.approvedBy, payments: input.payments, cashier: input.cashier, dueDate: input.dueDate };
  const made = await complete(store, at, shift, whole, { id: sale.id, saved: sale, before: held, seq });
  return { ...made, steps: [...made.steps, ...await letGo(store, sale.id)] };
}

// Voiding.

/** { sale, reason, voidedBy }. Only while the shift of the sale is open, and by someone other than the one who made it. */
export async function voidSale(store, input, ctx) {
  const { sale, lines, payments, returns } = await loadSale(store, input.sale);
  const reason = reasonOf(input, 'voiding this sale');
  if (sale.Kind === 'Return') fail('A return cannot be voided. Sell the goods again.', 'sale');
  if (sale.state !== 'Completed') fail('Only a finished sale can be voided.', 'sale');
  if (returns.length > 0) fail('Goods of this sale were already returned. Return the rest.', 'sale');
  const shifts = await Promise.all([sale.Shift, ...payments.map((p) => p.Shift)].map((id) => getOne(store, 'shift', id, 'The shift was not found.', 'sale')));
  if (shifts.some((shift) => shift.state !== 'Open')) fail('The shift of this sale is closed. Record a return instead.', 'sale');
  const at = { ...ctx, businessDate: sale.BusinessDate, id: () => ctx.id() };
  const back = await stockBack(store, at, sale, lines);
  const uses = await listAll(store, 'basicGoodsUse', { where: { Sale: sale.id }, state: 'Counted' });
  const steps = [
    transition(sale.id, 'Void', { VoidReason: reason, VoidedAt: nowText(ctx), VoidedBy: input.voidedBy }),
    ...payments.filter((p) => p.state === 'Posted').map((p) => transition(p.id, 'Void', { Key: p.id, VoidReason: reason })),
    ...await offTheBill(store, sale, reason), ...uses.map((use) => transition(use.id, 'Void')), ...back.steps,
  ];
  return command(at, steps, { id: sale.id, sale: sale.id, warnings: back.warnings });
}

async function stockBack(store, at, sale, lines) {
  const moved = lines.filter((line) => line.Level);
  const items = new Map((await Promise.all(moved.map((line) => store.get(line.Item)))).map((entry) => [entry.id, { ...entry.data, id: entry.id }]));
  const levels = await openLevels(store, moved.map((line) => ({ item: items.get(line.Item), location: line.Location })));
  const steps = moved.flatMap((line) => {
    const item = items.get(line.Item);
    const step = moveStep(at, { kind: 'SaleVoid', item, location: line.Location, source: sale.id });
    return bringIn(levels, item, line.Location, orZero(line.StockQty).neg(), orZero(line.StockValue).neg(), step);
  });
  return { steps, warnings: levels.warnings };
}
