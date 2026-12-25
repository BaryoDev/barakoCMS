// What was bought, what is still to come, and what is owed to suppliers.
import { costsOnAccount } from '../../construction/on-account.mjs';
import { ZERO, between, byId, cmp, dec, listAll, listNewest, nameFrom, namedBy, orZero, stored, sumOf, today } from '../commands/common.mjs';
import { ageOf, agesOf } from '../ages.mjs';
import { supplierBills } from '../payables.mjs';
import { receiptTotals } from '../receipt-totals.mjs';

const group = (rows, keyOf) => {
  const groups = new Map();
  for (const row of rows) groups.set(keyOf(row), [...(groups.get(keyOf(row)) ?? []), row]);
  return [...groups];
};

const bought = (lines) => {
  const [goods, returned] = [lines.filter((line) => !line.ReturnOf), lines.filter((line) => line.ReturnOf)];
  return { received: stored(sumOf(goods, 'LineTotal')), returned: stored(sumOf(returned, 'LineTotal').neg()), inputVat: stored(sumOf(lines, 'InputVat')), net: stored(sumOf(lines, 'NetCost')), total: stored(sumOf(lines, 'LineTotal')) };
};

/** { from, to }: deliveries less returns, by supplier. */
export async function purchasesBySupplier(store, { from, to }) {
  const [lines, suppliers] = await Promise.all([between(store, 'receiptLine', { from, to }), listAll(store, 'supplier')]);
  const named = byId(suppliers);
  const rows = group(lines, (line) => line.Supplier).map(([id, list]) => ({ supplier: id, name: nameFrom(named, id), deliveries: new Set(list.filter((l) => !l.ReturnOf).map((l) => l.Receipt)).size, ...bought(list) }));
  return { rows: rows.sort((a, b) => b.total - a.total), total: bought(lines) };
}

export async function purchasesByItem(store, { from, to }) {
  const [lines, items] = await Promise.all([between(store, 'receiptLine', { from, to }), listAll(store, 'item')]);
  const named = byId(items);
  const rows = group(lines, (line) => line.Item).map(([id, list]) => ({
    item: id, code: named.get(id)?.Code ?? '', name: nameFrom(named, id), unit: named.get(id)?.Unit ?? '', qty: sumOf(list, (l) => dec(l.Qty).mul(l.Factor)).toNumber(), ...bought(list),
  }));
  return { rows: rows.sort((a, b) => cmp(a.name, b.name)), total: bought(lines) };
}

export const NOT_NAMED = 'No supplier named';

/**
 * What is owed to each supplier at the end of a day, by how long it has been due: { date }. A row with the supplier '' holds what names none, and its bills
 * with `isCost` can still be given one.
 */
export async function payables(store, options, ctx) {
  const date = options?.date ?? today(ctx);
  const [{ rows, ahead }, suppliers] = await Promise.all([supplierBills(store, { date }), listAll(store, 'supplier')]);
  const named = byId(suppliers);
  const open = [...rows.filter((bill) => !bill.balance.isZero()).map((bill) => ({ supplier: bill.Supplier, bill, amount: bill.balance, age: ageOf(bill.DueDate, date) })),
    ...ahead.map(({ supplier, amount }) => ({ supplier, bill: null, amount: amount.neg(), age: 'notDue' }))];
  const shown = group(open, (row) => row.supplier).map(([id, list]) => ({
    supplier: id, name: id ? nameFrom(named, id) : NOT_NAMED, ...agesOf(list),
    bills: list.filter((row) => row.bill).map(({ bill, age }) => ({
      id: bill.id, number: bill.Number, what: bill.What ?? '', party: bill.Party ?? '', project: bill.Project ?? '', isCost: Boolean(bill.isCost), isByHand: Boolean(bill.isByHand), invoice: bill.SupplierInvoice ?? '', date: bill.BusinessDate, due: bill.DueDate, total: stored(bill.total), paid: stored(bill.paid), balance: stored(bill.balance), age,
    })),
  }));
  return { date, rows: shown.sort((a, b) => cmp(a.name, b.name)), totals: agesOf(open) };
}

/** Everything between the business and one supplier, with a running balance: { supplier, from, to }. */
export async function supplierStatement(store, { supplier, from = '0000-01-01', to = '9999-12-31' }) {
  const where = { Supplier: supplier };
  const [receipts, totals, payments, costs] = await Promise.all([
    listAll(store, 'receipt', { where }), receiptTotals(store, supplier), listAll(store, 'supplierPayment', { where, state: 'Posted' }), costsOnAccount(store, { supplier }),
  ]);
  const all = [
    ...receipts.map((row) => ({ id: row.id, at: row.createdAt, date: row.BusinessDate, number: row.Number, what: row.Kind, reference: row.SupplierInvoice ?? '', amount: orZero(totals.get(row.id)) })),
    ...costs.map((row) => ({ ...row, number: '', what: row.id === row.of ? 'Cost' : 'CostBack', detail: row.what })),
    ...payments.map((row) => ({ id: row.id, at: row.createdAt, date: row.BusinessDate, number: row.Number, what: 'Payment', reference: row.ChequeNumber ?? row.Reference ?? '', amount: dec(row.Amount).neg() })),
  ].sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at));
  const opening = sumOf(all.filter((row) => row.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((row) => row.date >= from && row.date <= to).map((row) => {
    balance = balance.add(row.amount);
    return { id: row.id, date: row.date, number: row.number, what: row.what, detail: row.detail ?? '', reference: row.reference, amount: stored(row.amount), balance: stored(balance) };
  });
  return { opening: stored(opening), rows, closing: stored(balance) };
}

/**
 * Orders with what was received and what is still to come: { state, supplier, id, newest }, approved ones when nothing is given. Lines and deliveries are
 * read for these orders only. `newest` takes that many at most and then says so in `capped`.
 */
export async function purchaseOrders(store, { state = 'Approved', supplier, id, newest } = {}) {
  const orders = await ordersOf(store, { state, supplier, id, newest });
  const parts = await Promise.all(orders.map(async (order) => {
    const [lines, receipts] = await Promise.all([listAll(store, 'purchaseLine', { where: { Order: order.id } }), listAll(store, 'receipt', { where: { Order: order.id } })]);
    const received = await Promise.all(receipts.map((receipt) => listAll(store, 'receiptLine', { where: { Receipt: receipt.id } })));
    return { order, own: lines.reverse(), received: new Map(group(received.flat().filter((row) => row.OrderLine), (row) => row.OrderLine).map(([line, list]) => [line, sumOf(list, 'Qty')])) };
  }));
  const [suppliers, items] = await Promise.all([namedBy(store, 'supplier', orders.map((order) => order.Supplier)), namedBy(store, 'item', parts.flatMap(({ own }) => own.map((line) => line.Item)))]);
  const rows = parts.map(({ order, own, received }) => ({
    ...order, supplierName: nameFrom(suppliers, order.Supplier), total: stored(sumOf(own, 'LineTotal')),
    lines: own.map((line) => {
      const got = received.get(line.id) ?? ZERO;
      const left = dec(line.Qty).sub(got);
      return { ...line, name: nameFrom(items, line.Item), received: got.toNumber(), left: left.cmp(0) > 0 ? left.toNumber() : 0 };
    }),
  }));
  return { rows, capped: Boolean(orders.capped) };
}

async function ordersOf(store, { state, supplier, id, newest }) {
  if (id) return [...(await namedBy(store, 'purchaseOrder', [id])).values()];
  const query = { where: supplier ? { Supplier: supplier } : {}, state };
  return newest ? listNewest(store, 'purchaseOrder', { ...query, limit: newest }) : listAll(store, 'purchaseOrder', query);
}
