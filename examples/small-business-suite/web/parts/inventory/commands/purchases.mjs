// Buying: orders, deliveries received in parts, goods sent back, and paying suppliers. A delivery never changes an earlier one: what is
// still to come is what was ordered less every delivery line of that order line.
import {
  MOST, ZERO, amountFrom, command, cost4, costFrom, create, daysFrom, dec, dueAfter, fail, flat, getOne, has, isBlank, itemsFor, listAll, monthOf, notMore, nowText, numberFrom, peso, qtyFrom,
  qtyText, reasonOf, shareOf, stored, sumOf, taxOn, today, transition, unitOf,
} from './common.mjs';
import { bringIn, openLevels, placeFor, takeOut } from './stock.mjs';
import { balanceDue, supplierBills } from '../payables.mjs';
import { isDay } from '../../../shell/dates.mjs';
import { vatInCost, withoutVat } from '../../shared/item-cost.mjs';
import { findMethod } from '../../shared/pay-methods.mjs';

const TOO_MANY = 'This is too many items for one delivery. Save it as two deliveries.';
const supplierOf = (store, id) => getOne(store, 'supplier', id, 'Choose the supplier.', 'supplier');
const orderOf = (store, id) => getOne(store, 'purchaseOrder', id, 'Choose the order.', 'order');

export async function addSupplier(store, input, ctx) {
  if (isBlank(input.name)) fail('Write the name of the supplier.', 'name');
  const step = create('supplier', ctx.id(), {
    Name: input.name.trim(), Contact: input.contact, Phone: input.phone, Email: input.email, Address: input.address, TaxId: input.taxId,
    ChargesVat: input.chargesVat ?? false, TermsDays: daysFrom(input.termsDays),
  });
  return command(ctx, [step], { id: step.id });
}

function costOf(value, item) {
  return cost4(costFrom(value, 'unitCost') ?? fail(`Write the cost of ${item.Name}.`, 'unitCost'));
}

function discountFrom(value) {
  const off = amountFrom(value, 'amountOff', 'The discount');
  if (off?.cmp(0) < 0) fail('The discount cannot be below zero.', 'amountOff');
  return off ? notMore(off, MOST.price, 'The discount', 'amountOff').toNumber() : undefined;
}

const textFrom = (value) => String(value ?? '').trim() || undefined;

function expiryFrom(value, item) {
  const day = textFrom(value);
  if (day && !isDay(day)) fail(`The expiry date of ${item.Name} is not a date.`, 'expiresOn');
  return day;
}

/** { supplier, location, lines: [{ item, unit, qty, unitCost }], expectedOn, termsDays, note, boughtFor, orderedBy, approvedBy }. With approvedBy it is approved at once. `boughtFor` is a note of the project or site; it charges nothing. */
export async function createOrder(store, input, ctx) {
  const [supplier, place] = await Promise.all([supplierOf(store, input.supplier), placeFor(store, input.location)]);
  if (!input.lines?.length) fail('Add at least one item.', 'lines');
  const items = await itemsFor(store, input.lines.map((line) => line.item));
  const id = ctx.id();
  const head = create('purchaseOrder', id, {
    Supplier: supplier.id, Location: place.id, OrderDate: today(ctx), ExpectedOn: input.expectedOn, TermsDays: daysFrom(input.termsDays ?? supplier.TermsDays),
    Note: input.note, BoughtFor: textFrom(input.boughtFor), OrderedBy: input.orderedBy,
  });
  const lines = await Promise.all(input.lines.map(async (line) => {
    const item = items.get(line.item);
    const unit = await unitOf(store, item, line.unit);
    const usual = isBlank(item.Cost) ? null : dec(item.Cost).mul(unit.factor);
    return create('purchaseLine', ctx.id(), { Order: id, Item: item.id, Unit: unit.name, Factor: unit.factor, Qty: qtyFrom(line.qty).toNumber(), UnitCost: costOf(line.unitCost ?? usual?.toNumber(), item) });
  }));
  const total = sumOf(lines.map((line) => store.preview('purchaseLine', line.data)), 'LineTotal');
  const approve = input.approvedBy ? [transition(id, 'Approve', { ApprovedBy: input.approvedBy })] : [];
  return command(ctx, [head, ...lines, ...approve], { id, total: stored(total) });
}

export async function approveOrder(store, input, ctx) {
  const order = await orderOf(store, input.order);
  if (order.state !== 'Draft') fail('This order is not waiting for approval.', 'order');
  return command(ctx, [transition(order.id, 'Approve', { ApprovedBy: input.approvedBy })], { id: order.id });
}

export async function cancelOrder(store, input, ctx) {
  const order = await orderOf(store, input.order);
  const reason = reasonOf(input, 'cancelling the order');
  if (order.state === 'Draft') return command(ctx, [transition(order.id, 'Cancel', { EndReason: reason })], { id: order.id });
  if (order.state !== 'Approved') fail('This order is already finished.', 'order');
  if ((await listAll(store, 'receipt', { where: { Order: order.id } })).length > 0) fail('Part of this order was received. Close the order instead.', 'order');
  return command(ctx, [transition(order.id, 'Withdraw', { EndReason: reason })], { id: order.id });
}

/** Ends an order that will not be completed. What was received stays as it is. */
export async function closeOrder(store, input, ctx) {
  const order = await orderOf(store, input.order);
  if (order.state !== 'Approved') fail('Only an approved order can be closed.', 'order');
  return command(ctx, [transition(order.id, 'Close', { EndReason: reasonOf(input, 'closing the order') })], { id: order.id });
}

/** The lines of an order with what was received and what is still to come. */
async function orderLines(store, orderId) {
  const lines = await listAll(store, 'purchaseLine', { where: { Order: orderId } });
  return Promise.all(lines.reverse().map(async (line) => {
    const received = sumOf(await listAll(store, 'receiptLine', { where: { OrderLine: line.id } }), 'Qty');
    const left = dec(line.Qty).sub(received);
    return { ...line, received: received.toNumber(), left: left.cmp(0) > 0 ? left.toNumber() : 0 };
  }));
}

/** VAT is on a line only when both sides are registered and the goods are not exempt. */
export async function vatFor(store, tax, supplier, items) {
  const exempt = new Set(has(store, 'itemTerms') ? (await listAll(store, 'itemTerms')).filter((row) => row.Vat !== 'Vatable').map((row) => row.Item) : []);
  return Object.fromEntries([...items.keys()].map((id) => [id, vatInCost(tax, exempt.has(id) ? 'Exempt' : 'Vatable', { chargesVat: Boolean(supplier.ChargesVat) })]));
}

/**
 * { supplier or order, location, supplierInvoice, termsDays, receivedBy, note, includesVat,
 *   lines: [{ orderLine, or item and unit, qty, unitCost, amountOff, overReason, free, lot, expiresOn }] }. `free` says that a line without a cost came free.
 * Costs are taken as written on the supplier's paper, VAT included unless includesVat is false. A business that is not registered cannot claim that VAT
 * back, so it writes what it pays.
 */
export async function receiveDelivery(store, input, ctx) {
  const order = input.order ? await orderOf(store, input.order) : null;
  if (order && order.state !== 'Approved') fail('Only an approved order can be received.', 'order');
  const supplier = await supplierOf(store, order?.Supplier ?? input.supplier);
  const place = await placeFor(store, input.location ?? order?.Location);
  const ordered = new Map((order ? await orderLines(store, order.id) : []).map((line) => [line.id, line]));
  const wanted = (input.lines ?? []).map((line) => ({ ...line, qty: numberFrom(line.qty, 'qty', 'The quantity') })).filter((line) => line.qty && !line.qty.isZero());
  if (wanted.length === 0) fail('Write how many were received.', 'lines');
  const chosen = wanted.map((line) => ({ ...line, from: line.orderLine ? ordered.get(line.orderLine) ?? fail('That line is not part of this order.', 'lines') : null }));
  const items = await itemsFor(store, chosen.map((line) => line.from?.Item ?? line.item));
  const levels = await openLevels(store, [...items.values()].map((item) => ({ item, location: place.id })));
  const tax = await taxOn(store, today(ctx));
  if (!tax.VatRegistered && supplier.ChargesVat && input.includesVat === false) fail('Write each cost with the VAT in it. This business is not registered for VAT, so that VAT is part of what the goods cost.', 'vat');
  const context = { store, ctx, supplier, place, items, levels, includesVat: input.includesVat ?? true, tax, vat: await vatFor(store, tax, supplier, items) };

  const receipt = create('receipt', ctx.id(), {
    Kind: 'Receipt', Supplier: supplier.id, Order: order?.id, Location: place.id, BusinessDate: today(ctx), Period: monthOf(today(ctx)), DueDate: dueAfter(ctx, daysFrom(input.termsDays ?? order?.TermsDays ?? supplier.TermsDays)),
    SupplierInvoice: input.supplierInvoice?.trim(), ReceivedBy: input.receivedBy, Note: input.note, BoughtFor: order?.BoughtFor,
  });
  const steps = [];
  const billed = [];
  for (const line of chosen) {
    const made = await deliveryLine(context, receipt.id, line);
    steps.push(...made.steps);
    billed.push(made.shown);
    if (line.from) line.from.left = dec(line.from.left).sub(line.qty).toNumber();
  }
  const complete = order && [...ordered.values()].every((line) => line.left <= 0);
  if (complete) steps.push(transition(order.id, 'Close', { EndReason: 'Everything was received.' }));
  return command(ctx, [receipt, ...steps], { id: receipt.id, total: stored(sumOf(billed, 'LineTotal')), orderComplete: Boolean(complete), warnings: levels.warnings }, TOO_MANY);
}

async function deliveryLine({ store, ctx, supplier, place, items, levels, includesVat, tax, vat }, receipt, line) {
  const { from } = line;
  const item = items.get(from?.Item ?? line.item);
  const unit = from ? { name: from.Unit, factor: from.Factor } : await unitOf(store, item, line.unit);
  const qty = qtyFrom(line.qty);
  if (from && qty.cmp(from.left) > 0 && isBlank(line.overReason)) fail(`Only ${qtyText(from.left)} of ${item.Name} is still to come. Say why more is accepted.`, 'overReason');
  // A cost on the item or on the order has the VAT in it. A bill that adds the VAT writes it without.
  const usual = withoutVat(from ? from.UnitCost ?? 0 : dec(item.Cost ?? 0).mul(unit.factor), includesVat ? 0 : vat[item.id]).round(4).toNumber();
  const step = create('receiptLine', ctx.id(), {
    Receipt: receipt, OrderLine: from?.id, Supplier: supplier.id, Item: item.id, Location: place.id, BusinessDate: today(ctx), Unit: unit.name, Factor: unit.factor,
    Qty: qty.toNumber(), UnitCost: costOf(line.unitCost ?? usual, item), AmountOff: discountFrom(line.amountOff),
    PriceIncludesVat: includesVat || !(vat[item.id] > 0), VatRate: vat[item.id], TaxSetting: vat[item.id] > 0 ? tax.id : undefined, OverReason: line.overReason,
    Lot: textFrom(line.lot), ExpiresOn: expiryFrom(line.expiresOn, item),
  });
  const shown = store.preview('receiptLine', step.data);
  if (dec(shown.Billed).cmp(0) < 0) fail(`The discount on ${item.Name} is more than its cost.`, 'amountOff');
  if (item.TrackStock && dec(shown.NetCost).isZero() && !line.free) fail(`Write what ${item.Name} cost, or mark it as free goods.`, 'unitCost');
  const steps = item.TrackStock ? bringIn(levels, item, place.id, qty.mul(unit.factor), dec(shown.NetCost), step) : [step];
  return { steps, shown };
}

/** The cost of one that gives this amount. It has four decimals, so a large quantity can miss by some centavos, which then go beside it. */
function costForAmount(amount, qty) {
  const restOf = (each) => amount.sub(each.mul(qty).round(2));
  const nearest = amount.div(qty).round(4);
  if (restOf(nearest).isZero()) return { UnitCost: nearest.toNumber() };
  const below = amount.mul(10000).div(qty).floor().div(10000);
  return { UnitCost: below.toNumber(), AmountOff: restOf(below).toNumber() };
}

/** { receipt, reason, lines: [{ line, qty }] }. The supplier takes back what it billed; stock leaves at average cost. */
export async function returnToSupplier(store, input, ctx) {
  const receipt = await getOne(store, 'receipt', input.receipt, 'Choose the delivery.', 'receipt');
  if (receipt.Kind !== 'Receipt') fail('This is already a return.', 'receipt');
  const reason = reasonOf(input, 'sending goods back');
  const received = new Map((await listAll(store, 'receiptLine', { where: { Receipt: receipt.id } })).map((line) => [line.id, line]));
  if (!input.lines?.length) fail('Choose what goes back.', 'lines');
  const chosen = input.lines.map(({ line: id, qty }) => {
    const line = received.get(id) ?? fail('That line is not part of this delivery.', 'lines');
    return { line, qty: qtyFrom(qty, 'qty', { most: dec(line.Qty).max(MOST.qty) }) };
  });
  const items = await itemsFor(store, chosen.map(({ line }) => line.Item));
  const levels = await openLevels(store, chosen.map(({ line }) => ({ item: items.get(line.Item), location: line.Location })));
  const head = create('receipt', ctx.id(), {
    Kind: 'Return', Supplier: receipt.Supplier, Location: receipt.Location, BusinessDate: today(ctx), Period: monthOf(today(ctx)), DueDate: today(ctx), SupplierInvoice: input.supplierInvoice, ReceivedBy: input.staff, Note: reason,
  });
  const steps = [];
  const billed = [];
  for (const { line, qty } of chosen) {
    const item = items.get(line.Item);
    const back = await listAll(store, 'receiptLine', { where: { ReturnOf: line.id } });
    const before = sumOf(back, 'Qty').neg();
    const left = dec(line.Qty).sub(before);
    if (qty.cmp(left) > 0) fail(`Only ${left.toString()} of ${item.Name} can still go back.`, 'qty');
    // What all of it together comes to, less what went back before, so that the last part always ends at nothing. The server does the same for the VAT.
    const amount = shareOf(line.LineTotal, line.Qty, ZERO, before.add(qty)).add(sumOf(back, 'LineTotal')).max(0);
    const step = create('receiptLine', ctx.id(), {
      Receipt: head.id, ReturnOf: line.id, Supplier: line.Supplier, Item: line.Item, Location: line.Location, BusinessDate: today(ctx), Unit: line.Unit, Factor: line.Factor,
      Qty: qty.neg().toNumber(), ...costForAmount(amount, qty), PriceIncludesVat: true, VatRate: line.VatRate, Lot: line.Lot, ExpiresOn: line.ExpiresOn,
    });
    billed.push(store.preview('receiptLine', step.data));
    steps.push(...(line.Level ? takeOut(levels, item, line.Location, qty.mul(line.Factor), step) : [step]));
  }
  return command(ctx, [head, ...steps], { id: head.id, total: stored(sumOf(billed, 'LineTotal').neg()), warnings: levels.warnings }, TOO_MANY);
}

/**
 * { supplier, method, amount, reference, bank, chequeNumber, receipt, cost, fromDrawer, note }: `receipt` or `cost` names the one bill it is for.
 * More than what is owed needs `advance: true`. Two people cannot pay one bill at the same moment: both payments would take the same place in the
 * account, and the server gives a place only once.
 */
export async function paySupplier(store, input, ctx) {
  const supplier = await supplierOf(store, input.supplier);
  const methods = await listAll(store, 'payMethod');
  const method = findMethod(methods, input.method) ?? fail('Choose how it is paid.', 'method');
  if (['OnCredit', 'FromDeposit'].includes(method.Kind)) fail('Choose money that leaves the business now.', 'method');
  const amount = amountFrom(input.amount) ?? fail('Write the amount.', 'amount');
  if (amount.cmp(0) <= 0) fail('The amount must be more than zero.', 'amount');
  notMore(amount, MOST.paid, 'The amount', 'amount');
  if (method.NeedsReference && isBlank(input.reference) && isBlank(input.chequeNumber)) fail(`Write the reference number of the ${method.Name} payment.`, 'reference');
  if (input.fromDrawer && method.Kind !== 'Cash') fail('Only cash can come from the drawer.', 'method');
  if (input.fromDrawer && !ctx.shift) fail('Open a shift first.', 'shift');
  // The report of the shift counts the money, so the payment has the day of the shift.
  const date = input.fromDrawer ? (await store.get(ctx.shift))?.data.BusinessDate ?? today(ctx) : today(ctx);
  const bills = await supplierBills(store, { supplier: supplier.id });
  const bill = input.receipt ?? input.cost;
  const owed = bill ? bills.rows.find((row) => row.id === bill)?.balance ?? ZERO : balanceDue(bills);
  if (amount.cmp(owed) > 0 && !input.advance) fail(`Only ${peso(owed)} is owed. Tick "advance" to pay ahead.`, 'amount');
  const seq = (await listAll(store, 'supplierPayment', { where: { Supplier: supplier.id } })).reduce((top, row) => Math.max(top, row.Seq ?? 0), 0) + 1;
  const step = create('supplierPayment', ctx.id(), {
    Supplier: supplier.id, Method: method.id, MethodKind: method.Kind, Amount: stored(amount), Seq: seq, BusinessDate: date, Period: monthOf(date), PaidAt: nowText(ctx), Shift: input.fromDrawer ? ctx.shift : undefined,
    Receipt: input.receipt, Cost: input.cost, Reference: input.reference, Bank: input.bank, ChequeNumber: input.chequeNumber, Note: input.note,
  });
  return command(ctx, [step], { id: step.id, balance: stored(owed.sub(amount)) });
}

/** Only on the day it was made, or while the shift that paid it is open. Later, the money coming back is a new entry in the books. */
export async function voidSupplierPayment(store, input, ctx) {
  const payment = await getOne(store, 'supplierPayment', input.payment, 'Choose the payment.', 'payment');
  if (payment.state !== 'Posted') fail('This payment was already voided.', 'payment');
  if (!payment.Shift && payment.BusinessDate < today(ctx)) fail('That day is finished. Record the money that came back in the books instead.', 'payment');
  if (payment.Shift && flat(await store.get(payment.Shift)).state !== 'Open') fail('The shift that paid this is closed.', 'payment');
  return command(ctx, [transition(payment.id, 'Void', { VoidReason: reasonOf(input, 'voiding this payment') })], { id: payment.id });
}
