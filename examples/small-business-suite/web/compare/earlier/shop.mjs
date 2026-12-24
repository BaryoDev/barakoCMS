// How the owner's earlier till and stock programs worked an amount out, faults included. Used only to explain differences: nothing in the suite is
// priced, counted or reported with these. Each function gives its answer as text, in the shape the comparison asks for. `off` is a set of faults to leave
// out, each named by the reason that explains it, so a difference can be followed to what really causes it.
import { dec, decFromBinary } from '../../engine/decimal.mjs';
import { cut, money, roundBinary, rounded, slipFigure, wholePeso } from './shop-rounding.mjs';

const NONE = new Set();
const ZERO = dec(0);
const HUNDRED = dec(100);
const BLANK = { report_shows: 'blank' };
const TAX_IN_REPORTS = '0.12';
const sum = (rows, of) => rows.reduce((total, row) => total.add(of(row)), ZERO);
const yesNo = (value) => (value ? 'yes' : 'no');
const isAboveZero = (value) => dec(value).cmp(0) > 0;
const savedCost = (value, off) => (off.has('costKept') ? dec(value) : cut(value));
const savedQty = (value, off) => (off.has('qtyKept') ? dec(value) : cut(value));

// The till.

/**
 * A line starts with a quantity of one, worked out in exact decimals. After another quantity is typed it is worked out in binary numbers, and after the
 * senior tick that follows it in decimals again. A quantity below zero became 1, which counts as typed. The senior price is the shelf price less 20
 * percent, with the VAT left in, and the tick works out VAT for goods without VAT as well.
 */
function tillLine({ price, quantity, vatable, senior_discountable: eligible, scanned_after_senior_box: late }, { senior_box_ticked: ticked, vat_rate: vatRate, senior_pwd_rate: seniorRate }, off) {
  const shelf = off.has('priceAsTyped') ? dec(price) : rounded(price);
  const qty = dec(quantity).cmp(0) < 0 ? dec(1) : dec(quantity);
  const isSenior = Boolean(ticked && eligible && (!late || off.has('seniorAllGoods')));
  const withVat = dec(1).add(vatRate);
  const share = isSenior ? dec(1).sub(seniorRate) : dec(1);
  const less = isSenior && vatable && off.has('seniorVatOut') ? withVat : dec(1);
  const isTyped = !dec(quantity).eq(1);
  const gross = off.has('grossRounded') ? rounded(shelf.mul(qty)) : null;
  const line = { shelf, qty, isTaxed: vatable && !(isSenior && off.has('seniorExempt')) && !(off.has('notRegistered') && dec(vatRate).isZero()) };
  if (off.has('exactHalf')) {
    const charged = (gross ?? shelf.mul(qty)).mul(share).div(less);
    Object.assign(line, { unit: shelf.mul(share).div(less), amount: rounded(charged), vat: rounded(charged.mul(vatRate).div(withVat)) });
  } else if (isTyped === isSenior) {
    const unit = shelf.mul(share).div(less);
    Object.assign(line, { unit, amount: rounded(gross ? gross.mul(share).div(less) : unit.mul(qty)), vat: rounded(qty.mul(unit.div(withVat)).mul(vatRate)) });
  } else {
    const unit = (shelf.toNumber() * share.toNumber()) / less.toNumber();
    const count = qty.toNumber();
    const amount = gross ? (gross.toNumber() * share.toNumber()) / less.toNumber() : unit * count;
    Object.assign(line, { unit: decFromBinary(unit), amount: roundBinary(amount), vat: roundBinary(count * (unit / withVat.toNumber()) * dec(vatRate).toNumber()) });
  }
  if (off.has('vatFromCharged')) line.vat = rounded(line.amount.mul(vatRate).div(withVat));
  const hasVat = vatable ? line.isTaxed : isSenior && !off.has('noVatOnVatFree');
  if (!hasVat) line.vat = ZERO;
  return line;
}

/** The most the suite takes as one price or one payment. */
export const isOverLimit = (...amounts) => amounts.some((amount) => dec(amount).cmp(10_000_000) > 0);

export function posLine({ line, ...sale }, off = NONE) {
  const { unit, vat, amount } = tillLine(line, sale, off);
  return { unit_price: money(unit), line_vat: money(vat), line_total: money(amount) };
}

/** The slip and the list of sales multiply the saved price and quantity again, both cut to two decimals. */
export function posSale({ lines, tendered, ...sale }, off = NONE) {
  const cash = tendered || 0;
  const worked = lines.map((line) => tillLine(line, sale, off));
  const total = sum(worked, (line) => line.amount);
  const withVat = worked.filter((line) => line.isTaxed);
  const taxed = sum(withVat, (line) => line.amount);
  const isCash = !off.has('wholeCentavos') || dec(cash).eq(dec(cash).round(2));
  const accepted = lines.length > 0 && isCash && dec(cash).cmp(total) >= 0 && !(off.has('tenMillion') && isOverLimit(cash, total));
  const vatable = off.has('vatSplitAddsUp') ? sum(withVat, (line) => line.amount.sub(line.vat)) : taxed.div(dec(1).add(sale.vat_rate));
  const answer = { total_due: money(total), vatable_sales: money(vatable), vat: money(sum(withVat, (line) => line.vat)), non_vat_sales: money(total.sub(taxed)), accepted: yesNo(accepted) };
  if (!accepted) return answer;
  const saved = worked.map((line) => savedLine(line, off));
  return {
    ...answer, line_totals: worked.map((line) => money(line.amount)), change: money(dec(cash).sub(total)),
    receipt_unit_prices: saved.map((line) => (off.has('slipPriceInFull') ? money : slipFigure)(off.has('slipShowsDiscount') ? line.shelf : line.unit)),
    receipt_line_amounts: saved.map((line) => (off.has('slipAmountInFull') ? money : slipFigure)(line.amount)),
    item_count: money(sum(saved, (line) => line.qty)), sales_list_amount: money(sum(saved, (line) => (off.has('amountFromLines') ? rounded(line.amount) : line.amount))),
  };
}

function savedLine({ shelf, unit, qty, amount }, off) {
  const saved = { shelf, unit: off.has('priceKept') || unit.eq(shelf) ? unit : cut(unit), qty: savedQty(qty, off) };
  const isWhole = saved.unit.eq(unit) && saved.qty.eq(qty);
  const isAsCharged = isWhole && (off.has('grossRounded') || !unit.eq(cut(unit)));
  return { ...saved, amount: isAsCharged ? amount : saved.unit.mul(saved.qty) };
}

/** Whole pesos after every step, and a voided sale that was not paid still used up credit. */
export function creditLimit({ credit_limit: limit, credit_sales_oldest_first: sales }, off = NONE) {
  const step = off.has('exactCredit') ? (value) => dec(value) : wholePeso;
  const owed = sales.filter((sale) => !sale.paid && !(sale.voided && off.has('voidFreesCredit')));
  const amount = (sale) => (off.has('exactCredit') ? rounded(sale.total) : sale.total);
  return { credit_left: money(owed.reduce((left, sale) => step(left.sub(amount(sale))), step(limit))) };
}

/** Voiding a sale did not bring its goods back, and a quantity below zero was sold as 1. */
export function stockBalance({ opening_quantity: opening, events }, off = NONE) {
  const save = (value) => savedQty(value, off);
  const next = {
    stock_loaded: (now, qty) => save(now.add(qty)), sold: (now, qty) => save(now.sub(qty.cmp(0) < 0 ? 1 : qty)), counted_and_set_to: (now, qty) => save(qty),
    sale_voided: (now, qty) => (off.has('voidReturnsGoods') && isAboveZero(qty) && hasFourDecimals(qty) ? save(now.add(qty)) : now),
  };
  const isRefused = ({ what, quantity }) => (off.has('refusedMovement') && (what === 'counted_and_set_to' ? dec(quantity).cmp(0) < 0 : !isAboveZero(quantity))) || isTooFine(quantity, off);
  let now = save(opening);
  const after = events.map((event) => {
    if (!isRefused(event)) now = next[event.what](now, dec(event.quantity));
    return money(now);
  });
  return { quantity_after_each_event: after, quantity_on_hand: money(now) };
}

const hasFourDecimals = (quantity) => dec(quantity).eq(dec(quantity).round(4));
const isTooFine = (quantity, off) => off.has('fourDecimals') && !hasFourDecimals(quantity);

export function unitConversion({ from_on_hand: from, to_on_hand: to, pieces_per_from_unit: a, pieces_per_to_unit: b, quantity_converted: qty }, off = NONE) {
  const isOpened = dec(a).cmp(b) < 0;
  const made = isOpened ? dec(qty).mul(dec(b).div(a)) : dec(qty).div(dec(a).div(b));
  const packs = isOpened ? dec(qty) : made;
  const holds = isOpened ? dec(b).div(a) : dec(a).div(b);
  const isRefused = (off.has('evenPack') && !holds.eq(holds.round(4))) || (off.has('wholePacks') && (!packs.eq(packs.floor()) || !isAboveZero(packs))) || (off.has('packOnHand') && dec(from).cmp(qty) < 0);
  const [left, right] = isRefused ? [from, to] : [dec(from).sub(qty), dec(to).add(made)];
  return { from_on_hand_after: money(savedQty(left, off)), to_on_hand_after: money(savedQty(right, off)) };
}

export function markupPrice({ cost, markup_percent: percent }, off = NONE) {
  if ((off.has('costFirst') && !isAboveZero(cost)) || (off.has('markupAboveZero') && dec(percent).cmp(0) < 0)) return {};
  const price = dec(cost).mul(HUNDRED.add(percent)).div(HUNDRED);
  return { selling_price_on_screen: money(price), selling_price_saved: money(off.has('priceRounded') ? price : cut(price)) };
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
export function xReading({ sales, reading_date: day, cashier }, off = NONE) {
  const today = soldOn(sales, day);
  const own = today.filter((sale) => sale.cashier === cashier);
  if (own.length === 0) return BLANK;
  const before = kept(sales).filter((sale) => dayOf(sale) < day);
  const gross = money(totals(own));
  const count = String(own.length);
  const isFirst = before.length === 0;
  return {
    gross_sales: gross, tax: money(taxes(own)), net_sales: money(netOf(own)), non_vat: money(sum(own, (sale) => sale.non_vat)), transactions: count, customers: count, vat_line: off.has('vatFigure') ? money(taxes(own)) : gross,
    previous_reading: isFirst && !off.has('zeroNotBlank') ? 'blank' : money(netOf(before)), running_total: isFirst && !off.has('firstDayCounts') ? 'blank' : money(netOf(before).add(netOf(today))),
  };
}

/** The cost of today, not of the day of the sale. */
function costOf(items, item, off) {
  return savedCost(items[item]?.cost || 0, off);
}

/** What the goods of some sale lines cost. */
function lineCosts(items, lines, off) {
  return sum(lines, (line) => {
    const cost = savedQty(line.quantity, off).mul(costOf(items, line.item, off));
    return off.has('costPerLine') ? rounded(cost) : cost;
  });
}

/** The tax inside an amount, whatever the goods. */
const taxInside = (amount) => rounded(dec(amount).mul(TAX_IN_REPORTS).div('1.12'), 6);

function taxOf(sales, gross, off) {
  const isCounted = (line) => !off.has('noTaxOnVatFree') || line.free.isZero();
  if (off.has('taxByLine')) return sum(sales.flatMap((sale) => sale.lines).filter(isCounted), (line) => rounded(taxInside(line.amount)));
  return taxInside(off.has('noTaxOnVatFree') ? gross.sub(sum(sales, (sale) => sale.non_vat)) : gross);
}

/** Tax is taken as 12/112 of all sales, goods without VAT included, and the cash line shows gross sales. Net sales are rounded before the cost is taken off. */
function salesStatus(own, everyone, items, off) {
  if (own.length === 0) return BLANK;
  const gross = totals(own);
  const tax = taxOf(own, gross, off);
  const net = rounded(gross.sub(tax));
  const lines = own.flatMap((sale) => sale.lines);
  const cost = lineCosts(items, lines, off);
  const ofCost = (value) => (lines.length === 0 ? 'blank' : money(value));
  const paidBy = (sales, type) => sales.filter((sale) => sale.pay_type === type);
  const charged = paidBy(off.has('ownCharges') ? own : everyone, 'credit');
  const count = String(own.length);
  return {
    gross_sales: money(gross), total_tax: money(tax), net_sales: money(net), total_cost: ofCost(cost), gross_profit: ofCost(net.sub(cost)),
    cash_sales_line: money(off.has('cashIsCash') ? totals(paidBy(own, 'cash')) : gross), total_charge: charged.length === 0 && !off.has('zeroNotBlank') ? 'blank' : money(totals(charged)), sales_count: count, customers: count,
  };
}

export function dailyStatus({ items, sales, report_date: day }, off = NONE) {
  const today = soldOn(sales, day);
  return salesStatus(today, today, items, off);
}

/** The charge line holds the credit sales of all cashiers. */
export function cashierStatus({ items, sales, report_date: day, cashier }, off = NONE) {
  const today = soldOn(sales, day);
  return salesStatus(today.filter((sale) => sale.cashier === cashier), today, items, off);
}

export function salesPerCashier({ sales, from_date: from, to_date: to }) {
  const within = kept(sales).filter((sale) => dayOf(sale) >= from && dayOf(sale) <= to);
  return {
    rows: groupBy(within, (sale) => sale.cashier).map((list) => ({
      cashier: list[0].cashier, transactions: String(list.length), sales: money(totals(list)), tax: money(taxes(list)), net_sales: money(netOf(list)),
    })),
  };
}

export function paymentTypes({ sales, report_date: day }, off = NONE) {
  const listed = soldOn(sales, day).filter((sale) => !off.has('nothingPaid') || !dec(sale.total).isZero());
  const groups = groupBy(listed, (sale) => [sale.pay_type, sale.cashier]);
  return { rows: groups.map((list) => ({ pay_type: list[0].pay_type, cashier: list[0].cashier, total: money(totals(list)) })) };
}

export function transactionList({ sales, report_date: day }) {
  const today = soldOn(sales, day);
  return { rows: today.map((sale) => ({ sale: sale.sale, amount: money(sale.total) })), rows_shown: String(today.length), total: money(totals(today)) };
}

/** Profit still has the VAT in it, and an item sold at two prices is on two rows. The last line shows a ratio where a percent is meant. */
export function productSales({ items, sales, report_date: day }, off = NONE) {
  const lines = soldOn(sales, day).flatMap((sale) => sale.lines);
  const worth = (line) => (off.has('amountFromLines') ? rounded(dec(line.quantity).mul(line.price_charged)) : savedQty(line.quantity, off).mul(line.price_charged));
  const figures = (list) => {
    const [sold, cost] = [sum(list, worth), lineCosts(items, list, off)];
    const net = off.has('profitAfterVat') ? sold.sub(sum(list, (line) => line.vat)) : sold;
    return { quantity: sum(list, (line) => savedQty(line.quantity, off)), sold, cost, net, profit: net.sub(cost) };
  };
  const all = figures(lines);
  const share = (profit, of, blank) => (of.isZero() ? blank : profit.div(of));
  const percentOf = ({ profit, net, cost }) => (off.has('profitAfterVat') ? net.isZero() ? 'blank' : rounded(profit.div(net), 4).mul(HUNDRED) : rounded(share(profit.mul(HUNDRED), cost, ZERO), 6));
  const ratio = off.has('marginOnSales') ? all.net.isZero() ? 'blank' : rounded(all.profit.div(all.net), 4) : share(all.profit, all.cost, 'blank');
  const shown = (value) => (value === 'blank' ? value : money(value));
  return {
    rows: groupBy(lines, (line) => [line.item, money(line.price_charged)]).map((list) => {
      const row = figures(list);
      return {
        item: list[0].item, price: money(list[0].price_charged), quantity: money(row.quantity), cost_total: money(row.cost), sales_total: money(row.sold), profit: money(row.profit), gross_profit_percent: shown(percentOf(row)),
      };
    }),
    total_quantity: off.has('noMixedQuantity') ? null : money(all.quantity), total_sales: money(all.sold), overall_margin_ratio: shown(ratio),
  };
}

/** Every credit sale ever made, paid and voided ones among them. */
export function creditCharges({ sales }, off = NONE) {
  const isListed = (sale) => !off.has('onlyWhatIsOwed') || (!sale.voided && isAboveZero(sale.total));
  const credit = sales.filter((sale) => sale.pay_type === 'credit' && isListed(sale));
  return { rows: credit.map((sale) => ({ sale: sale.sale, amount: money(sale.total) })), rows_shown: String(credit.length) };
}

// Buying and stock.

/** The screen adds up what was typed; what is saved and printed has the quantity cut. Lines are rounded only for display, so they need not add up. */
function document(lines, accepted, off) {
  const add = (amounts) => money(sum(amounts, (amount) => (off.has('linesAddUp') ? rounded(amount) : amount)));
  const answer = { accepted: yesNo(accepted), screen_total: add(lines.map((line) => dec(line.cost).mul(line.quantity))) };
  if (!accepted) return answer;
  const saved = lines.filter((line) => !off.has('zeroLineLeftOut') || !dec(line.quantity).isZero()).map((line) => ({ qty: savedQty(line.quantity, off), cost: savedCost(line.cost, off) }));
  const amounts = saved.map((line) => line.qty.mul(line.cost));
  return { ...answer, saved_quantities: saved.map((line) => money(line.qty)), printed_line_totals: amounts.map(money), printed_total: add(amounts) };
}

export const order = ({ lines }, off = NONE) => document(lines, lines.length > 0 && lines.every((line) => !dec(line.quantity).isZero()), off);
export const receiving = ({ lines }, off = NONE) => document(lines, lines.length > 0, off);

const isMade = ({ kind, quantity }, off) => !isTooFine(quantity, off) && (!off.has('refusedMovement') || kind === 'adjustment' || isAboveZero(quantity));
const madeOf = (movements, item, off) => movements.filter((move) => move.item === item && isMade(move, off));
const moved = (movements, off, ...kinds) => sum(movements.filter((move) => kinds.includes(move.kind)), (move) => savedQty(move.quantity, off));
const onHand = (movements, off) => moved(movements, off, 'adjustment', 'received').sub(moved(movements, off, 'sold'));

/**
 * The quantity beside each item adds up every movement of any kind, so orders count as stock and sales are added. An item left without a count is
 * taken as counted zero. The change is what is saved, so it is the change that is cut and not the count.
 */
export function stockAdjustment({ items, movements, typed_quantity: typed }, off = NONE) {
  const isCounted = (count) => count !== undefined && count !== null && !isTooFine(count, off) && !(off.has('refusedMovement') && dec(count).cmp(0) < 0);
  const changes = items.map(({ item, cost }) => {
    const made = madeOf(movements, item, off);
    const have = onHand(made, off);
    const current = off.has('onHandOnly') ? have : moved(made, off, 'adjustment', 'purchase_order', 'received', 'sold');
    const differs = off.has('onlyCountedItems') && !isCounted(typed[item]) ? ZERO : dec(typed[item] ?? 0).sub(current);
    const [change, worth] = [savedQty(differs, off), savedCost(cost, off)];
    return { item, current, differs, change, after: have.add(change), value: off.has('valueKept') ? move(keptValue(made, worth, off), change).moved : change.mul(worth) };
  });
  return {
    changes: changes.filter((row) => !row.differs.isZero()).map((row) => ({ item: row.item, current_shown: money(row.current), change: money(row.change) })),
    adjustment_value: money(sum(changes, (row) => row.value)), inventory_list_after: changes.map((row) => ({ item: row.item, on_hand: money(row.after) })),
  };
}

/** The value is for what is expected, goods still on order included. */
export function inventoryList({ items, movements }, off = NONE) {
  return {
    rows: items.map(({ item, cost }) => {
      const made = madeOf(movements, item, off);
      const have = onHand(made, off);
      const coming = off.has('ordersMatched') ? stillToCome(made, off) : moved(made, off, 'purchase_order').sub(moved(made, off, 'received'));
      const valued = off.has('valueOnHand') ? have : have.add(coming);
      const worth = savedCost(cost, off);
      return { item, on_hand: money(have), on_order: money(coming), expected: money(have.add(coming)), value: money(off.has('valueKept') ? keptValue(made, worth, off).value.add(valued.sub(have).mul(worth)) : valued.mul(worth)) };
    }),
  };
}

/** What is left to come when a delivery lowers only the orders made before it. */
const stillToCome = (movements, off) => movements.reduce((left, { kind, quantity }) => {
  const qty = savedQty(quantity, off);
  if (kind === 'purchase_order') return left.add(qty);
  return kind === 'received' ? left.sub(qty.min(left)) : left;
}, ZERO);

/**
 * Stock with its value kept beside it: every movement is worth a whole number of centavos, and the last piece takes what is left of the value. A delivery
 * is one movement for each order it fills, and one for what nobody ordered.
 */
function keptValue(movements, cost, off) {
  let level = { qty: ZERO, value: ZERO, average: dec(cost), moved: ZERO };
  const orders = [];
  for (const { kind, quantity } of movements) {
    const qty = savedQty(quantity, off);
    if (kind === 'purchase_order') orders.push(qty);
    else if (kind === 'received') for (const part of filled(orders, qty)) level = move(level, part, cost);
    else level = move(level, kind === 'sold' ? qty.neg() : qty);
  }
  return level;
}

function filled(orders, qty) {
  const parts = [];
  let left = qty;
  while (orders.length > 0 && isAboveZero(left)) {
    const part = left.min(orders[0]);
    parts.push(part);
    left = left.sub(part);
    if (part.eq(orders[0])) orders.shift();
    else orders[0] = orders[0].sub(part);
  }
  return left.isZero() ? parts : [...parts, left];
}

/** What comes in without a cost of its own is worth the average. */
function move({ qty: before, value, average }, change, cost = average) {
  if (change.isZero()) return { qty: before, value, average, moved: ZERO };
  const [size, after] = [change.abs(), before.add(change)];
  if (change.cmp(0) < 0) {
    const out = !isAboveZero(before) ? rounded(size.mul(average)) : size.cmp(before) < 0 ? rounded(value.mul(size).div(before)) : value.add(rounded(size.sub(before).mul(average)));
    return level(after, value.sub(out), average, out.neg());
  }
  const worth = rounded(size.mul(cost));
  const ends = before.cmp(0) >= 0 ? value.add(worth) : isAboveZero(after) ? rounded(worth.mul(after).div(size)) : rounded(value.mul(after).div(before));
  return level(after, ends, rounded(worth.div(size), 4), ends.sub(value));
}

const level = (qty, value, average, moved) => ({ qty, value, average: isAboveZero(qty) ? rounded(value.div(qty), 4) : average, moved });

/** Ordered less received over all time. Nothing about payments. */
export function supplierBalances({ transactions }, off = NONE) {
  const worth = (list, kind) => sum(list.filter((entry) => entry.kind === kind && isKept(entry, off)).flatMap((entry) => entry.lines), (line) => {
    const amount = savedQty(line.quantity, off).mul(savedCost(line.cost, off));
    return off.has('linesAddUp') ? rounded(amount) : amount;
  });
  return {
    rows: groupBy(transactions, (entry) => entry.supplier).map((list) => {
      const [ordered, received] = [worth(list, 'purchase_order'), worth(list, 'received')];
      const onlyOwed = off.has('owedNotOrdered');
      return { supplier: list[0].supplier, purchase_cost: onlyOwed ? null : money(ordered), received_cost: money(received), balance: money(onlyOwed ? received : ordered.sub(received)) };
    }),
  };
}

/** A paper with a quantity below zero, or with nothing on it, is one the suite does not take. */
const isKept = ({ lines }, off) => !lines.some((line) => isTooFine(line.quantity, off)) && (!off.has('aboveZero') || (lines.every((line) => dec(line.quantity).cmp(0) >= 0) && lines.some((line) => isAboveZero(line.quantity))));

const allDecimals = (value) => (value.eq(value.round(2)) ? money(value) : value.toString());

/** Anything that is not a number, a blank included, became a quantity of 1. */
export function typedOrder({ lines }, off = NONE) {
  const read = (text) => {
    const [, before, digits, after] = /^\s*([+-]?)\s*(\d[\d,]*\.?\d*|\.\d+)([+-]?)\s*$/.exec(String(text ?? '')) ?? [];
    if (!digits || (before && after)) return dec(1);
    const size = dec(digits.replaceAll(',', ''));
    return before === '-' || after === '-' ? size.neg() : size;
  };
  const used = lines.map((line) => ({ qty: read(line.quantity_typed), price: line.unit_price }));
  return { quantities_used: used.map((line) => allDecimals(line.qty)), total_amount: money(sum(used, (line) => (off.has('linesAddUp') ? rounded(line.qty.mul(line.price)) : line.qty.mul(line.price)))) };
}
