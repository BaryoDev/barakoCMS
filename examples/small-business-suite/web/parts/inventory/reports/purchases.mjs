// What was bought, what is still to come, and what is owed to suppliers.
import { ZERO, between, byId, cmp, dec, listAll, orZero, stored, sumOf, today } from '../commands/common.mjs';
import { ageOf, agesOf } from '../ages.mjs';
import { supplierBills } from '../payables.mjs';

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
  const rows = group(lines, (line) => line.Supplier).map(([id, list]) => ({ supplier: id, name: named.get(id)?.Name ?? '', deliveries: new Set(list.filter((l) => !l.ReturnOf).map((l) => l.Receipt)).size, ...bought(list) }));
  return { rows: rows.sort((a, b) => b.total - a.total), total: bought(lines), capped: lines.capped };
}

export async function purchasesByItem(store, { from, to }) {
  const [lines, items] = await Promise.all([between(store, 'receiptLine', { from, to }), listAll(store, 'item')]);
  const named = byId(items);
  const rows = group(lines, (line) => line.Item).map(([id, list]) => ({
    item: id, code: named.get(id)?.Code ?? '', name: named.get(id)?.Name ?? '', unit: named.get(id)?.Unit ?? '', qty: sumOf(list, (l) => dec(l.Qty).mul(l.Factor)).toNumber(), ...bought(list),
  }));
  return { rows: rows.sort((a, b) => cmp(a.name, b.name)), total: bought(lines), capped: lines.capped };
}

/** What is owed to each supplier at the end of a day, by how long it has been due: { date }. */
export async function payables(store, options, ctx) {
  const date = options?.date ?? today(ctx);
  const [{ rows, ahead, capped }, suppliers] = await Promise.all([supplierBills(store, { date }), listAll(store, 'supplier')]);
  const named = byId(suppliers);
  const open = [...rows.filter((bill) => !bill.balance.isZero()).map((bill) => ({ supplier: bill.Supplier, bill, amount: bill.balance, age: ageOf(bill.DueDate, date) })),
    ...ahead.map(({ supplier, amount }) => ({ supplier, bill: null, amount: amount.neg(), age: 'notDue' }))];
  const shown = group(open, (row) => row.supplier).map(([id, list]) => ({
    supplier: id, name: named.get(id)?.Name ?? '', ...agesOf(list),
    bills: list.filter((row) => row.bill).map(({ bill, age }) => ({
      id: bill.id, number: bill.Number, invoice: bill.SupplierInvoice ?? '', date: bill.BusinessDate, due: bill.DueDate, total: stored(bill.total), paid: stored(bill.paid), balance: stored(bill.balance), age,
    })),
  }));
  return { date, rows: shown.sort((a, b) => cmp(a.name, b.name)), totals: agesOf(open), capped };
}

/** Everything between the business and one supplier, with a running balance: { supplier, from, to }. */
export async function supplierStatement(store, { supplier, from = '0000-01-01', to = '9999-12-31' }) {
  const where = { Supplier: supplier };
  const [receipts, lines, payments] = await Promise.all([listAll(store, 'receipt', { where }), listAll(store, 'receiptLine', { where }), listAll(store, 'supplierPayment', { where, state: 'Posted' })]);
  const totals = new Map(group(lines, (line) => line.Receipt).map(([id, list]) => [id, sumOf(list, 'LineTotal')]));
  const all = [
    ...receipts.map((row) => ({ id: row.id, at: row.createdAt, date: row.BusinessDate, number: row.Number, what: row.Kind, reference: row.SupplierInvoice ?? '', amount: orZero(totals.get(row.id)) })),
    ...payments.map((row) => ({ id: row.id, at: row.createdAt, date: row.BusinessDate, number: row.Number, what: 'Payment', reference: row.ChequeNumber ?? row.Reference ?? '', amount: dec(row.Amount).neg() })),
  ].sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at));
  const opening = sumOf(all.filter((row) => row.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((row) => row.date >= from && row.date <= to).map((row) => {
    balance = balance.add(row.amount);
    return { id: row.id, date: row.date, number: row.number, what: row.what, reference: row.reference, amount: stored(row.amount), balance: stored(balance) };
  });
  return { opening: stored(opening), rows, closing: stored(balance), capped: [receipts, lines, payments].some((list) => list.capped) };
}

/** Orders with what was received and what is still to come: { state }, approved ones when not given. */
export async function purchaseOrders(store, { state = 'Approved' } = {}) {
  const [orders, lines, receipts, suppliers, items] = await Promise.all([
    listAll(store, 'purchaseOrder', { state }), listAll(store, 'purchaseLine'), listAll(store, 'receiptLine'), listAll(store, 'supplier'), listAll(store, 'item'),
  ]);
  const [supplier, item] = [byId(suppliers), byId(items)];
  const received = new Map(group(receipts.filter((row) => row.OrderLine), (row) => row.OrderLine).map(([id, list]) => [id, sumOf(list, 'Qty')]));
  const rows = orders.map((order) => {
    const own = lines.filter((line) => line.Order === order.id).reverse();
    return {
      ...order, supplierName: supplier.get(order.Supplier)?.Name ?? '', total: stored(sumOf(own, 'LineTotal')),
      lines: own.map((line) => {
        const got = received.get(line.id) ?? ZERO;
        const left = dec(line.Qty).sub(got);
        return { ...line, name: item.get(line.Item)?.Name ?? '', received: got.toNumber(), left: left.cmp(0) > 0 ? left.toNumber() : 0 };
      }),
    };
  });
  return { rows, capped: [orders, lines, receipts].some((list) => list.capped) };
}
