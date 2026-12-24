// How the owner's earlier till and stock programs worked an amount out, faults included. Used only to explain differences: nothing in the suite is
// priced, counted or reported with these. Each function gives its answer as text, in the shape the comparison asks for.
import { dec, decFromBinary } from '../../engine/decimal.mjs';

const ZERO = dec(0);
const HUNDRED = dec(100);
const BLANK = { report_shows: 'blank' };
const TAX_IN_REPORTS = '0.12';
const money = (value) => dec(value).toFixed(2);
const sum = (rows, of) => rows.reduce((total, row) => total.add(of(row)), ZERO);
const yesNo = (value) => (value ? 'yes' : 'no');

/** Saved figures had two decimals, and any more were cut off. */
function cut(value) {
  const cents = dec(value).mul(100);
  return (cents.cmp(0) < 0 ? cents.ceiling() : cents.floor()).div(100);
}

/** Halves go to the even number. */
function wholePeso(value) {
  const below = dec(value).floor();
  const half = dec(value).sub(below).cmp('0.5');
  const isOdd = below.coef % 2n !== 0n;
  return half > 0 || (half === 0 && isOdd) ? below.add(1) : below;
}

/**
 * Two decimals the way the old runtime rounded a binary number: times 100, half or more away from zero. A price such as 3.50 has a VAT of exactly
 * 0.375, which is held as slightly less, so it becomes 0.37.
 */
function roundBinary(value) {
  const cents = value * 100;
  const whole = Math.trunc(cents);
  return dec((Math.abs(cents - whole) >= 0.5 ? whole + Math.sign(cents) : whole) / 100);
}

// The till.

/**
 * A line just scanned is worked out in exact decimals. After its quantity or price is changed, and that includes the senior tick, it is worked out in
 * binary numbers. The senior price is the shelf price less 20 percent, with the VAT left in.
 */
function tillLine({ price, quantity, vatable, senior_discountable: eligible, scanned_after_senior_box: late }, { senior_box_ticked: ticked, vat_rate: vatRate, senior_pwd_rate: seniorRate }) {
  const shelf = dec(price).round(2);
  const qty = dec(quantity).cmp(0) < 0 ? dec(1) : dec(quantity);
  const isSenior = ticked && eligible && !late;
  if (qty.eq(1) && !isSenior) return { unit: shelf, qty, amount: shelf, vatable, vat: vatable ? shelf.div(dec(1).add(vatRate)).mul(vatRate).round(2) : ZERO };
  const unit = isSenior ? shelf.toNumber() * dec(1).sub(seniorRate).toNumber() : shelf.toNumber();
  const count = qty.toNumber();
  const vat = vatable ? roundBinary(count * (unit / dec(1).add(vatRate).toNumber()) * dec(vatRate).toNumber()) : ZERO;
  return { unit: decFromBinary(unit), qty, amount: roundBinary(unit * count), vatable, vat };
}

export function posLine({ line, ...sale }) {
  const { unit, vat, amount } = tillLine(line, sale);
  return { unit_price: money(unit), line_vat: money(vat), line_total: money(amount) };
}

/** The slip and the list of sales multiply the saved price and quantity again, both cut to two decimals. */
export function posSale({ lines, tendered, ...sale }) {
  const worked = lines.map((line) => tillLine(line, sale));
  const total = sum(worked, (line) => line.amount);
  const taxed = sum(worked.filter((line) => line.vatable), (line) => line.amount);
  const accepted = lines.length > 0 && dec(tendered).cmp(total) >= 0;
  const answer = {
    total_due: money(total), vatable_sales: money(taxed.div(dec(1).add(sale.vat_rate))), vat: money(sum(worked, (line) => line.vat)), non_vat_sales: money(total.sub(taxed)), accepted: yesNo(accepted),
  };
  if (!accepted) return answer;
  const saved = worked.map(({ unit, qty }) => ({ unit: cut(unit), qty: cut(qty) }));
  return {
    ...answer, line_totals: worked.map((line) => money(line.amount)), change: money(dec(tendered).sub(total)), receipt_unit_prices: saved.map((line) => money(line.unit)),
    receipt_line_amounts: saved.map((line) => money(line.unit.mul(line.qty))), item_count: money(sum(saved, (line) => line.qty)), sales_list_amount: money(sum(saved, (line) => line.unit.mul(line.qty))),
  };
}

/** Whole pesos after every step, and a voided sale that was not paid still used up credit. */
export function creditLimit({ credit_limit: limit, credit_sales_oldest_first: sales }) {
  return { credit_left: money(sales.filter((sale) => !sale.paid).reduce((left, sale) => wholePeso(left.sub(sale.total)), wholePeso(limit))) };
}

/** Voiding a sale did not bring its goods back. */
export function stockBalance({ opening_quantity: opening, events }) {
  const next = {
    stock_loaded: (now, qty) => cut(now.add(qty)), sold: (now, qty) => cut(now.sub(qty)), counted_and_set_to: (now, qty) => cut(qty), sale_voided: (now) => now,
  };
  let now = cut(opening);
  const after = events.map(({ what, quantity }) => {
    now = next[what](now, dec(quantity));
    return money(now);
  });
  return { quantity_after_each_event: after, quantity_on_hand: money(now) };
}

export function unitConversion({ from_on_hand: from, to_on_hand: to, pieces_per_from_unit: a, pieces_per_to_unit: b, quantity_converted: qty }) {
  const made = dec(a).cmp(b) < 0 ? dec(qty).mul(dec(b).div(a)) : dec(qty).div(dec(a).div(b));
  return { from_on_hand_after: money(cut(dec(from).sub(qty))), to_on_hand_after: money(cut(dec(to).add(made))) };
}

export function markupPrice({ cost, markup_percent: percent }) {
  const price = dec(cost).mul(HUNDRED.add(percent)).div(HUNDRED);
  return { selling_price_on_screen: money(price), selling_price_saved: money(cut(price)) };
}

// The till reports. A voided sale is left out of all of them but the list of credit sales.

const dayOf = (sale) => sale.sold_at.slice(0, 10);
const kept = (sales) => sales.filter((sale) => !sale.voided);
const soldOn = (sales, day) => kept(sales).filter((sale) => dayOf(sale) === day);
const totals = (sales) => sum(sales, (sale) => sale.total);
const taxes = (sales) => sum(sales, (sale) => sale.vat);
const netOf = (sales) => totals(sales).sub(taxes(sales));

function groupBy(rows, keyOf) {
  const groups = new Map();
  for (const row of rows) {
    const key = JSON.stringify(keyOf(row));
    groups.set(key, [...(groups.get(key) ?? []), row]);
  }
  return [...groups.values()];
}

/** The VAT line shows gross sales, customers are counted as sales, and the running total mixes in what every other cashier sold. */
export function xReading({ sales, reading_date: day, cashier }) {
  const today = soldOn(sales, day);
  const own = today.filter((sale) => sale.cashier === cashier);
  if (own.length === 0) return BLANK;
  const before = kept(sales).filter((sale) => dayOf(sale) < day);
  const gross = money(totals(own));
  const count = String(own.length);
  return {
    gross_sales: gross, tax: money(taxes(own)), net_sales: money(netOf(own)), non_vat: money(sum(own, (sale) => sale.non_vat)), transactions: count, customers: count, vat_line: gross,
    previous_reading: before.length === 0 ? 'blank' : money(netOf(before)), running_total: before.length === 0 ? 'blank' : money(netOf(before).add(netOf(today))),
  };
}

/** Tax is taken as 12/112 of all sales, goods without VAT included, and the cash line shows gross sales. */
function salesStatus(own, everyone, items) {
  if (own.length === 0) return BLANK;
  const gross = totals(own);
  const tax = gross.mul(TAX_IN_REPORTS).div('1.12');
  const cost = sum(own.flatMap((sale) => sale.lines), (line) => dec(line.quantity).mul(items[line.item]?.cost ?? 0));
  const charged = everyone.filter((sale) => sale.pay_type === 'credit');
  const count = String(own.length);
  return {
    gross_sales: money(gross), total_tax: money(tax), net_sales: money(gross.sub(tax)), total_cost: money(cost), gross_profit: money(gross.sub(tax).sub(cost)),
    cash_sales_line: money(gross), total_charge: charged.length === 0 ? 'blank' : money(totals(charged)), sales_count: count, customers: count,
  };
}

export function dailyStatus({ items, sales, report_date: day }) {
  const today = soldOn(sales, day);
  return salesStatus(today, today, items);
}

/** The charge line holds the credit sales of all cashiers. */
export function cashierStatus({ items, sales, report_date: day, cashier }) {
  const today = soldOn(sales, day);
  return salesStatus(today.filter((sale) => sale.cashier === cashier), today, items);
}

export function salesPerCashier({ sales, from_date: from, to_date: to }) {
  const within = kept(sales).filter((sale) => dayOf(sale) >= from && dayOf(sale) <= to);
  return {
    rows: groupBy(within, (sale) => sale.cashier).map((list) => ({
      cashier: list[0].cashier, transactions: String(list.length), sales: money(totals(list)), tax: money(taxes(list)), net_sales: money(netOf(list)),
    })),
  };
}

export function paymentTypes({ sales, report_date: day }) {
  const groups = groupBy(soldOn(sales, day), (sale) => [sale.pay_type, sale.cashier]);
  return { rows: groups.map((list) => ({ pay_type: list[0].pay_type, cashier: list[0].cashier, total: money(totals(list)) })) };
}

export function transactionList({ sales, report_date: day }) {
  const today = soldOn(sales, day);
  return { rows: today.map((sale) => ({ sale: sale.sale, amount: money(sale.total) })), rows_shown: String(today.length), total: money(totals(today)) };
}

/** Profit still has the VAT in it, and an item sold at two prices is on two rows. The last line shows a ratio where a percent is meant. */
export function productSales({ items, sales, report_date: day }) {
  const lines = soldOn(sales, day).flatMap((sale) => sale.lines);
  const rows = groupBy(lines, (line) => [line.item, money(line.price_charged)]).map((list) => {
    const [{ item, price_charged: price }] = list;
    const quantity = sum(list, (line) => line.quantity);
    const cost = quantity.mul(items[item]?.cost ?? 0);
    const sold = quantity.mul(price);
    return { item, price, quantity, cost, sold, percent: cost.isZero() ? ZERO : sold.sub(cost).mul(100).div(cost) };
  });
  const [cost, sold] = [sum(rows, (row) => row.cost), sum(rows, (row) => row.sold)];
  return {
    rows: rows.map((row) => ({
      item: row.item, price: money(row.price), quantity: money(row.quantity), cost_total: money(row.cost), sales_total: money(row.sold), profit: money(row.sold.sub(row.cost)), gross_profit_percent: money(row.percent),
    })),
    total_quantity: money(sum(rows, (row) => row.quantity)), total_sales: money(sold), overall_margin_ratio: cost.isZero() ? 'blank' : money(sold.sub(cost).div(cost)),
  };
}

/** Every credit sale ever made, paid and voided ones among them. */
export function creditCharges({ sales }) {
  const credit = sales.filter((sale) => sale.pay_type === 'credit');
  return { rows: credit.map((sale) => ({ sale: sale.sale, amount: money(sale.total) })), rows_shown: String(credit.length) };
}

// Buying and stock.

/** The screen adds up what was typed; what is saved and printed has the quantity cut. Lines are rounded only for display, so they need not add up. */
function document(lines, accepted) {
  const answer = { accepted: yesNo(accepted), screen_total: money(sum(lines, (line) => dec(line.cost).mul(line.quantity))) };
  if (!accepted) return answer;
  const saved = lines.map((line) => ({ qty: cut(line.quantity), amount: cut(line.quantity).mul(line.cost) }));
  return { ...answer, saved_quantities: saved.map((line) => money(line.qty)), printed_line_totals: saved.map((line) => money(line.amount)), printed_total: money(sum(saved, (line) => line.amount)) };
}

export const order = ({ lines }) => document(lines, lines.length > 0 && lines.every((line) => !dec(line.quantity).isZero()));
export const receiving = ({ lines }) => document(lines, lines.length > 0);

const moved = (movements, item, ...kinds) => sum(movements.filter((move) => move.item === item && kinds.includes(move.kind)), (move) => cut(move.quantity));
const onHand = (movements, item) => moved(movements, item, 'adjustment', 'received').sub(moved(movements, item, 'sold'));

/**
 * The quantity beside each item adds up every movement of any kind, so orders count as stock and sales are added. An item left without a count is
 * taken as counted zero.
 */
export function stockAdjustment({ items, movements, typed_quantity: typed }) {
  const changes = items.map(({ item, cost }) => {
    const current = moved(movements, item, 'adjustment', 'purchase_order', 'received', 'sold');
    return { item, cost, current, change: cut(dec(typed[item] ?? 0).sub(current)) };
  });
  return {
    changes: changes.filter((row) => !row.change.isZero()).map((row) => ({ item: row.item, current_shown: money(row.current), change: money(row.change) })),
    adjustment_value: money(sum(changes, (row) => row.change.mul(row.cost))), inventory_list_after: changes.map((row) => ({ item: row.item, on_hand: money(onHand(movements, row.item).add(row.change)) })),
  };
}

/** The value is for what is expected, goods still on order included. */
export function inventoryList({ items, movements }) {
  return {
    rows: items.map(({ item, cost }) => {
      const have = onHand(movements, item);
      const coming = moved(movements, item, 'purchase_order').sub(moved(movements, item, 'received'));
      return { item, on_hand: money(have), on_order: money(coming), expected: money(have.add(coming)), value: money(have.add(coming).mul(cost)) };
    }),
  };
}

/** Ordered less received over all time. Nothing about payments. */
export function supplierBalances({ transactions }) {
  const worth = (list, kind) => sum(list.filter((entry) => entry.kind === kind).flatMap((entry) => entry.lines), (line) => cut(line.quantity).mul(line.cost));
  return {
    rows: groupBy(transactions, (entry) => entry.supplier).map((list) => {
      const [ordered, received] = [worth(list, 'purchase_order'), worth(list, 'received')];
      return { supplier: list[0].supplier, purchase_cost: money(ordered), received_cost: money(received), balance: money(ordered.sub(received)) };
    }),
  };
}

/** Anything that is not a number, a blank included, became a quantity of 1. */
export function typedOrder({ lines }) {
  const read = (text) => {
    const [, before, digits, after] = /^\s*([+-]?)\s*(\d[\d,]*\.?\d*|\.\d+)([+-]?)\s*$/.exec(String(text ?? '')) ?? [];
    if (!digits || (before && after)) return dec(1);
    const size = dec(digits.replaceAll(',', ''));
    return before === '-' || after === '-' ? size.neg() : size;
  };
  const used = lines.map((line) => ({ qty: read(line.quantity_typed), price: line.unit_price }));
  return { quantities_used: used.map((line) => money(line.qty)), total_amount: money(sum(used, (line) => line.qty.mul(line.price))) };
}
