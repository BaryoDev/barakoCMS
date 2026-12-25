// Sales reports. A returned line is a line with a quantity below zero on the day it came back, so every total here is what was sold less what was
// returned that day. Voided sales are left out and shown on their own.
import { between, byId, cmp, dec, listAll, orZero, stored, sumOf } from '../../inventory/commands/common.mjs';
import { STATUTORY, discountOf } from '../commands/pricing.mjs';
import { isMoneyBack, methodName } from '../commands/money.mjs';

const FINISHED = new Set(['Completed', 'Returned']);
const MANILA_HOURS = 8;
export const customerName = (customer) => customer?.Company || [customer?.LastName, customer?.FirstName].filter(Boolean).join(', ') || '';
/** Who else typed a sale than the cashier whose name is on it, or ''. */
export const typedBy = (staff, { Cashier, EnteredBy }) => {
  const by = EnteredBy ? staff.find((person) => person.UserId === EnteredBy) : null;
  return by && by.id !== Cashier && EnteredBy !== staff.find((person) => person.id === Cashier)?.UserId ? by.Name : '';
};
/** "Maria", or "Maria, entered by Noel". */
export const cashierName = (staff, sale) => [staff.find((person) => person.id === sale.Cashier)?.Name ?? '', typedBy(staff, sale)].filter(Boolean).join(', entered by ');

const hourOf = (instant) => (new Date(instant).getUTCHours() + MANILA_HOURS) % 24;

/** The finished sales of { from, to }, returns among them, and their lines, each line with its sale. */
export async function soldIn(store, { from, to }) {
  const [sales, lines] = await Promise.all([between(store, 'sale', { from, to }), between(store, 'saleLine', { from, to })]);
  const known = byId(sales.filter((sale) => FINISHED.has(sale.state)));
  return { sales: [...known.values()], all: sales, lines: lines.filter((line) => known.has(line.Sale)).map((line) => ({ ...line, sale: known.get(line.Sale) })), capped: Boolean(sales.capped || lines.capped) };
}

/** The money figures of any set of lines. `net` is without VAT; the margin is profit as a share of net sales. */
export function figures(lines) {
  const total = sumOf(lines, 'LineTotal');
  const vat = sumOf(lines, 'VatAmount');
  const cost = sumOf(lines, 'Cost');
  const net = total.sub(vat);
  const profit = net.sub(cost);
  return {
    sold: stored(sumOf(lines.filter((line) => !line.ReturnOf), 'LineTotal')), returned: stored(sumOf(lines.filter((line) => line.ReturnOf), 'LineTotal').neg()),
    discount: stored(sumOf(lines, discountOf)), total: stored(total), vat: stored(vat), net: stored(net), cost: stored(cost), profit: stored(profit),
    margin: net.isZero() ? null : profit.div(net).round(4).toNumber(),
  };
}

export function group(rows, keyOf) {
  const groups = new Map();
  for (const row of rows) groups.set(keyOf(row), [...(groups.get(keyOf(row)) ?? []), row]);
  return [...groups];
}

/** Customers served: someone named on several sales counts once, and each sale without a name is one customer. */
export const customersOf = (sales) => new Set(sales.filter((sale) => sale.Kind !== 'Return').map((sale) => sale.Customer ?? sale.id)).size;

function visits(lines) {
  const sales = [...new Map(lines.map((line) => [line.Sale, line.sale])).values()];
  return { sales: sales.filter((sale) => sale.Kind !== 'Return').length, customers: customersOf(sales) };
}

const byTotal = (a, b) => b.total - a.total || cmp(a.name, b.name);

async function salesBy(store, range, keyOf, describe, order = byTotal) {
  const { lines, capped } = await soldIn(store, range);
  const rows = group(lines, keyOf).map(([key, list]) => ({ ...describe(key, list), ...visits(list), ...figures(list) }));
  return { rows: rows.sort(order), total: { ...visits(lines), ...figures(lines) }, capped };
}

export const salesByDay = (store, range) => salesBy(store, range, (line) => line.BusinessDate, (date) => ({ date, name: date }), (a, b) => cmp(a.date, b.date));

export async function salesByCategory(store, range) {
  const named = byId(await listAll(store, 'itemCategory'));
  return salesBy(store, range, (line) => line.Category ?? '', (id) => ({ category: id || null, name: named.get(id)?.Name ?? 'No category' }));
}

export async function salesByCashier(store, range) {
  const staff = await listAll(store, 'staff');
  return salesBy(store, range, (line) => `${line.sale.Cashier}|${typedBy(staff, line.sale)}`, (key, [{ sale }]) => ({ cashier: sale.Cashier, name: cashierName(staff, sale) }));
}

/**
 * Items with quantity in the item's own unit. Sorted by sales. With { byPrice: true } an item has a row for each price it was sold at, with that `price`
 * and the unit it is for; discounts are not taken off it.
 */
export async function salesByItem(store, { byPrice = false, ...range }) {
  const named = byId(await listAll(store, 'item'));
  const describe = (key, list) => {
    const [{ Item: id, Unit, UnitPrice }] = list;
    const item = named.get(id);
    return { item: id, code: item?.Code ?? '', name: item?.Name ?? list[0].Description, unit: item?.Unit ?? '', qty: sumOf(list, (line) => dec(line.Qty).mul(line.Factor)).toNumber(), ...(byPrice && { price: UnitPrice, priceUnit: Unit }) };
  };
  return salesBy(store, range, (line) => (byPrice ? `${line.Item}|${line.Unit}|${line.UnitPrice}` : line.Item), describe);
}

/** The same figures with the highest profit first, for seeing what earns. */
export async function profitByItem(store, range) {
  const report = await salesByItem(store, range);
  return { ...report, rows: report.rows.sort((a, b) => b.profit - a.profit || cmp(a.name, b.name)) };
}

/** Tickets and sales by the hour they were finished, 0 to 23. */
export const hourlySales = (store, range) => salesBy(store, range, (line) => hourOf(line.sale.CompletedAt), (hour) => ({ hour, name: `${String(hour).padStart(2, '0')}:00` }), (a, b) => a.hour - b.hour);

/** VAT figures of the sales: vatable, VAT, exempt and zero rated, after returns. */
export function vatSummary(lines) {
  const plain = lines.filter((line) => !(line.VatRate > 0));
  const zero = plain.filter((line) => line.VatClass === 'ZeroRated');
  const statutory = lines.filter((line) => STATUTORY.includes(line.DiscountKind));
  const total = sumOf(lines, 'LineTotal');
  const vat = sumOf(lines, 'VatAmount');
  const vatable = sumOf(lines.filter((line) => line.VatRate > 0), 'VatableSales');
  const zeroRated = sumOf(zero, 'LineTotal');
  return {
    vatable: stored(vatable), vat: stored(vat), zeroRated: stored(zeroRated), exempt: stored(total.sub(vat).sub(vatable).sub(zeroRated)), lessVat: stored(sumOf(lines, 'LessVat')),
    statutoryDiscount: stored(sumOf(statutory, discountOf)), otherDiscount: stored(sumOf(lines.filter((line) => !statutory.includes(line)), discountOf)), total: stored(total),
  };
}

/** Money received and given back at the till by way of paying: { from, to }. Sales on account or to a room are listed but are not money. */
export async function salesByMeans(store, range) {
  const [payments, methods] = await Promise.all([between(store, 'payment', range), listAll(store, 'payMethod')]);
  const named = byId(methods);
  const own = payments.filter((p) => p.Sale && p.state === 'Posted');
  const rows = group(own, (p) => p.Method ?? p.MethodKind).map(([id, list]) => {
    const [out, received] = [list.filter(isMoneyBack), list.filter((p) => !isMoneyBack(p))];
    const [taken, back] = [sumOf(received, 'Amount'), sumOf(out, 'Amount')];
    return { method: id, name: methodName(named, list[0]), means: list[0].MethodKind, count: list.length, received: stored(taken), refunded: stored(back), net: stored(taken.sub(back)), isMoney: !['OnCredit', 'ToRoom'].includes(list[0].MethodKind) };
  }).sort((a, b) => b.net - a.net || cmp(a.name, b.name));
  const money = rows.filter((row) => row.isMoney);
  return { rows, total: { received: stored(sumOf(money, 'received')), refunded: stored(sumOf(money, 'refunded')), net: stored(sumOf(money, 'net')) }, capped: payments.capped };
}

/** Every discount given, line by line, with the ID it was given on: { from, to }. A returned line takes its discount back. */
export async function discountRegister(store, range) {
  const [{ lines, capped }, staff, customers] = await Promise.all([soldIn(store, range), listAll(store, 'staff'), listAll(store, 'customer')]);
  const [people, buyers] = [byId(staff), byId(customers)];
  const rows = lines.filter((line) => !discountOf(line).isZero() || !orZero(line.LessVat).isZero()).sort((a, b) => cmp(a.BusinessDate, b.BusinessDate) || cmp(a.sale.Number, b.sale.Number) || a.LineNo - b.LineNo).map((line) => ({
    id: line.id, date: line.BusinessDate, sale: line.Sale, number: line.sale.Number, kind: line.DiscountKind, idNumber: line.DiscountIds ?? '', customer: line.DiscountNames ?? '', name: line.Description, qty: line.Qty,
    gross: line.Gross, lessVat: line.LessVat, discount: stored(discountOf(line)), basicCovered: line.BasicCovered ?? null, reason: line.PriceReason ?? '', total: line.LineTotal,
    buyer: customerName(buyers.get(line.sale.Customer)) || line.sale.CustomerName || '', approvedBy: people.get(line.ApprovedBy)?.Name ?? '',
  }));
  const totals = group(rows, (row) => row.kind).map(([kind, list]) => ({ kind, count: list.length, gross: stored(sumOf(list, 'gross')), lessVat: stored(sumOf(list, 'lessVat')), discount: stored(sumOf(list, 'discount')) }));
  return { rows, totals, capped };
}

/** Returns, voided sales, dropped tickets and lowered prices: { from, to }. */
export async function returnsAndVoids(store, range) {
  const { all, lines, capped } = await soldIn(store, range);
  const people = await listAll(store, 'staff');
  const staff = byId(people);
  const totals = new Map(group(lines, (line) => line.Sale).map(([id, list]) => [id, sumOf(list, 'LineTotal')]));
  const row = (sale, reason, by, amount) => ({ id: sale.id, number: sale.Number, date: sale.BusinessDate, cashier: cashierName(people, sale), approvedBy: staff.get(by)?.Name ?? '', reason: reason ?? '', amount: stored(amount) });
  const byNumber = (a, b) => cmp(a.number, b.number);
  const returns = all.filter((sale) => sale.Kind === 'Return' && FINISHED.has(sale.state)).map((sale) => row(sale, sale.Reason, sale.ApprovedBy, orZero(totals.get(sale.id)).neg())).sort(byNumber);
  const voids = all.filter((sale) => sale.state === 'Voided').map((sale) => row(sale, sale.VoidReason, sale.VoidedBy, orZero(sale.Total))).sort(byNumber);
  const dropped = all.filter((sale) => sale.state === 'Cancelled').map((sale) => row(sale, sale.EndReason, null, orZero(sale.Basket?.total))).sort(byNumber);
  const lowered = lines.filter((line) => !line.ReturnOf && line.ListPrice != null && dec(line.UnitPrice).cmp(line.ListPrice) < 0).map((line) => ({
    id: line.id, number: line.sale.Number, date: line.BusinessDate, name: line.Description, listPrice: line.ListPrice, price: line.UnitPrice, qty: line.Qty, reason: line.PriceReason ?? '', approvedBy: staff.get(line.ApprovedBy)?.Name ?? '',
  }));
  return { returns, voids, dropped, lowered, totals: { returns: stored(sumOf(returns, 'amount')), voids: stored(sumOf(voids, 'amount')) }, capped };
}


