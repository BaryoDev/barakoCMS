// Each calculation of the till, purchasing and stock, done twice from the same facts: by the earlier method, and by the suite's own commands and
// reports in a small shop made for it. The reason for a field that differs is found by working the earlier method again without its faults.
import { dec } from '../../engine/decimal.mjs';
import { listAll } from '../../parts/inventory/commands/common.mjs';
import { adjustStock, makePack, openPack } from '../../parts/inventory/commands.mjs';
import { adjustments, purchaseOrders, purchasesBySupplier, reorder, supplierStatement } from '../../parts/inventory/reports.mjs';
import { collect, quote } from '../../parts/pos/commands.mjs';
import { customerCredit, dayReport, receivables, salesByCashier, salesByDay, salesByItem, shiftReport, ticket } from '../../parts/pos/reports.mjs';
import { soldIn, vatSummary } from '../../parts/pos/reports/sales.mjs';
import { addDays } from '../../shell/dates.mjs';
import * as before from '../earlier/shop.mjs';
import { causeOf, causesOf, isTooLarge, restated } from './shop-causes.mjs';
import { Shop, attempt, listPrice, number, payTypeOf } from './shop-desk.mjs';

export { SHOP_REASONS } from './shop-causes.mjs';

const START = '0000-01-01';
/** The reorder report lists an item at or below this level, so with it every item is listed. */
const ALWAYS_LISTED = 1e9;
const BLANK = 'blank';
const money = (value) => dec(value).toFixed(2);
const count = (value) => String(value);
const hasTwoDecimals = (value) => dec(value).eq(dec(value).round(2));
const isMissing = (value) => value === null || value === undefined;
/** Rows may come in any order; a plain list follows the lines of the input. */
const same = (a, b) => {
  const plain = (value) => (typeof value?.[0] === 'object' ? value.map((row) => JSON.stringify(row)).sort() : value);
  return JSON.stringify(plain(a)) === JSON.stringify(plain(b));
};

const classes = new WeakMap(); // Worked out once for the sales of an input, however often the reason is looked for.

function ofSales(method) {
  return (input, off) => {
    if (!classes.has(input.sales)) classes.set(input.sales, vatClasses(input.sales));
    return method({ ...input, sales: restated(input.sales, classes.get(input.sales), off) }, off);
  };
}

/** The earlier method of each calculation: (input, off), where `off` is the set of its faults to leave out. */
export const EARLIER = {
  pos_line: before.posLine, pos_sale: before.posSale, pos_credit_limit: before.creditLimit, pos_stock_balance: before.stockBalance, pos_unit_conversion: before.unitConversion, pos_markup_price: before.markupPrice,
  pos_x_reading: ofSales(before.xReading), pos_daily_sales_status_report: ofSales(before.dailyStatus), pos_cashier_sales_status_report: ofSales(before.cashierStatus),
  pos_sales_per_cashier_report: ofSales(before.salesPerCashier), pos_payment_type_report: ofSales(before.paymentTypes), pos_transaction_list_report: ofSales(before.transactionList),
  pos_product_sales_report: ofSales(before.productSales), pos_credit_charge_report: ofSales(before.creditCharges),
  biz_purchase_order: before.order, biz_receiving_report: before.receiving, biz_sales_order: before.order, biz_stock_adjustment: before.stockAdjustment, biz_inventory_report: before.inventoryList,
  biz_supplier_balance_report: before.supplierBalances, suite_purchase_order: before.typedOrder,
};

/**
 * A field the suite gives no figure for becomes null. `refused` is the reason when the suite
 * takes none of the input.
 */
function compared(calc, input, suite, { refused } = {}) {
  const work = (off) => EARLIER[calc](input, off);
  const earlier = work(new Set());
  const answer = { ...Object.fromEntries(Object.keys(earlier).map((field) => [field, null])), ...suite };
  const differing = Object.keys(answer).filter((field) => isMissing(answer[field]) || !same(earlier[field], answer[field]));
  const isRefusedPaper = 'accepted' in answer && earlier.accepted !== answer.accepted;
  const reasonFor = (field) => {
    const asked = isRefusedPaper && (isMissing(answer[field]) || isMissing(earlier[field])) ? 'accepted' : field;
    return causeOf(causesOf(calc, asked, input), work, (figures) => (isMissing(answer[asked]) ? isMissing(figures[asked]) : same(figures[asked], answer[asked])), isMissing(answer[asked]) ? undefined : (figures) => figures[asked]);
  };
  return { earlier, suite: answer, reasons: Object.fromEntries(differing.map((field) => [field, refused ?? reasonFor(field)])) };
}

// The till.

const SENIOR = { kind: 'Senior', id: 'sample', name: 'Sample' };
const isAboveZero = (row) => dec(row.quantity).cmp(0) > 0;
const hasTooFine = (rows) => rows.some((row) => !dec(row.quantity).eq(dec(row.quantity).round(4)));
const refusal = (rows) => (rows.length === 0 ? 'nothingToSave' : rows.some((row) => before.isOverLimit(row.price ?? 0)) ? 'tenMillion' : rows.some((row) => isBelowZero(row.cost ?? 0)) ? 'factBelowZero' : !rows.every(isAboveZero) ? 'aboveZero' : hasTooFine(rows) ? 'fourDecimals' : 'causeNotFound');

/** The price list has two decimals. A price with more is typed on the line. */
const typedPrice = (price) => (isMissing(listPrice(price)) ? price : undefined);
const isBelowZero = (value) => dec(value).cmp(0) < 0;

/** The lines of a ticket, each with an item of its own, and what they would come to. A ticket the suite refuses has no `priced`. */
async function tillWith(lines, { senior_box_ticked: ticked, vat_rate: vatRate, senior_pwd_rate: seniorRate }) {
  const shop = await Shop.open({ vatRate, seniorRate });
  if (lines.some((row) => before.isOverLimit(row.price))) return { shop };
  await shop.openShift();
  const discount = ticked ? SENIOR : undefined;
  const basket = [];
  for (const row of lines) basket.push({ item: await shop.addItem({ name: row.item, price: listPrice(row.price), vatable: row.vatable, senior: row.senior_discountable }), qty: row.quantity, price: typedPrice(row.price) });
  const price = (wanted) => quote(shop.store, { lines: wanted, discount }, { now: shop.now, businessDate: shop.day });
  return { shop, basket, discount, price, priced: await attempt(() => price(basket)) };
}

async function posLine(input) {
  const { basket: [wanted] = [], price, priced } = await tillWith([input.line], input);
  if (!priced) return compared('pos_line', input, {}, { refused: refusal([input.line]) });
  const [line] = priced.lines;
  const [one] = (await price([{ ...wanted, qty: 1 }])).lines;
  return compared('pos_line', input, { unit_price: money(one.LineTotal), line_vat: money(line.VatAmount), line_total: money(line.LineTotal) });
}

async function posSale(input) {
  const { shop, basket, discount, priced } = await tillWith(input.lines, input);
  if (!priced) return compared('pos_sale', input, { accepted: 'no' }, { refused: refusal(input.lines) });
  const split = vatSummary(priced.lines);
  const sold = await attempt(() => shop.sell(basket, { discount, payments: [{ method: 'Cash', tendered: number(input.tendered || 0) }] }));
  const suite = {
    total_due: money(priced.totals.total), vatable_sales: money(split.vatable), vat: money(split.vat), non_vat_sales: money(split.exempt), accepted: sold ? 'yes' : 'no', ...(sold && await slipOf(shop, sold.sale)),
  };
  return compared('pos_sale', input, suite);
}

async function slipOf(shop, sale) {
  const [slip, day] = [await ticket(shop.store, { sale }), await salesByDay(shop.store, { from: shop.day, to: shop.day })];
  return {
    line_totals: slip.lines.map((line) => money(line.total)), change: money(slip.change), receipt_unit_prices: slip.lines.map((line) => money(line.price)), receipt_line_amounts: slip.lines.map((line) => money(line.total)),
    item_count: money(slip.items), sales_list_amount: money(day.total.total),
  };
}

async function posCreditLimit(input) {
  if (before.isOverLimit(input.credit_limit, ...input.credit_sales_oldest_first.map((row) => row.total))) return compared('pos_credit_limit', input, {}, { refused: 'tenMillion' });
  const shop = await Shop.open();
  await shop.openShift();
  const customer = await shop.customer();
  for (const row of input.credit_sales_oldest_first) {
    const { sale, onAccount } = await shop.sellOnAccount([{ item: await shop.addItem({ name: 'Goods', price: listPrice(row.total) }), qty: 1, price: typedPrice(row.total) }], customer);
    if (row.paid && onAccount > 0) await shop.do(collect, { sale, method: 'Cash' });
    if (row.voided) await shop.voidSale(sale);
  }
  const { data } = await shop.store.get(customer);
  await shop.store.update(customer, { ...data, CreditLimit: number(input.credit_limit) });
  const { left } = await customerCredit(shop.store, { customer });
  return compared('pos_credit_limit', input, { credit_left: money(left) });
}

async function posStockBalance(input) {
  const { opening_quantity: opening, events } = input;
  if (hasTooFine([{ quantity: opening }])) return compared('pos_stock_balance', input, {}, { refused: 'fourDecimals' });
  const shop = await Shop.open();
  await shop.openShift();
  const item = await shop.addItem({ name: 'Goods', cost: 1, price: 1, tracked: true });
  const sold = [];
  const sell = async (quantity) => sold.push({ quantity: dec(quantity), sale: (await shop.sell([{ item, qty: quantity }])).sale });
  const voided = events.filter((event, index) => event.what === 'sale_voided' && isAboveZero(event) && !soldBefore(events, index));
  for (const { quantity } of voided) await attempt(() => sell(quantity));
  await shop.setStock(item, opening);

  const doing = {
    stock_loaded: (qty) => shop.receive([{ item, qty }]), sold: sell, counted_and_set_to: (qty) => shop.countAs(item, qty),
    sale_voided: async (qty) => {
      const at = sold.findLastIndex((row) => row.quantity.eq(qty));
      if (at >= 0) await shop.voidSale(sold.splice(at, 1)[0].sale);
    },
  };
  const after = [];
  for (const { what, quantity } of events) {
    await attempt(() => doing[what](quantity));
    after.push(money((await shop.inStock(item)).qty));
  }
  return compared('pos_stock_balance', input, { quantity_after_each_event: after, quantity_on_hand: money((await shop.inStock(item)).qty) });
}

/** Whether the sale voided here is one of the events, and not one made before the first of them. */
function soldBefore(events, index) {
  const of = (what) => events.slice(0, index).filter((event) => event.what === what && dec(event.quantity).eq(events[index].quantity)).length;
  return of('sold') > of('sale_voided');
}

/** A factor is how many of a unit make one of the largest, so a box is 1 where a piece is 12. The unit with the smaller factor is the pack. */
async function posUnitConversion(input) {
  const { from_on_hand: fromHas, to_on_hand: toHas, pieces_per_from_unit: a, pieces_per_to_unit: b, quantity_converted: quantity } = input;
  if (hasTooFine([{ quantity: fromHas }, { quantity: toHas }])) return compared('pos_unit_conversion', input, {}, { refused: 'fourDecimals' });
  const shop = await Shop.open();
  await shop.openShift();
  const [from, to] = [await shop.addItem({ name: 'First unit', cost: 1, price: 1, tracked: true }), await shop.addItem({ name: 'Second unit', cost: 1, price: 1, tracked: true })];
  await shop.setStock(from, fromHas);
  await shop.setStock(to, toHas);
  const isOpened = dec(a).cmp(b) <= 0;
  await attempt(async () => {
    const pack = await shop.addPack(isOpened ? { item: from, holds: to, factor: dec(b).div(a).toString() } : { item: to, holds: from, factor: dec(a).div(b).toString() });
    return isOpened ? shop.do(openPack, { pack, packs: quantity }) : shop.do(makePack, { pack, pieces: quantity });
  });
  const [left, right] = [await shop.inStock(from), await shop.inStock(to)];
  return compared('pos_unit_conversion', input, { from_on_hand_after: money(left.qty), to_on_hand_after: money(right.qty) });
}

async function posMarkupPrice(input) {
  const shop = await Shop.open();
  const item = await shop.addItem({ name: 'Goods', cost: input.cost });
  const { price, saved } = await attempt(() => shop.priceFromMarkup(item, input.markup_percent)) ?? {};
  return compared('pos_markup_price', input, isMissing(price) ? {} : { selling_price_on_screen: money(price), selling_price_saved: money(saved) });
}

// The till reports.

/** The sales of the input keyed in at the till on their own day by their own cashier, at the prices charged. */
async function keyedIn({ items = {}, sales }) {
  const inOrder = [...sales].sort((a, b) => (a.sold_at < b.sold_at ? -1 : a.sold_at > b.sold_at ? 1 : 0));
  const shop = await Shop.open();
  const taxed = vatClasses(sales);
  const known = new Map(); // An item sold at two prices is entered once for each, so each price is the one on the price list.
  shop.names = new Map();
  for (const sale of inOrder.filter((each) => !isTooLarge(each))) {
    shop.at(...sale.sold_at.split(' '));
    await shop.openShift(sale.cashier);
    const lines = [];
    for (const line of sale.lines.filter(isAboveZero)) {
      const vatable = dec(line.price_charged).isZero() || taxed(sale, line.item); // Goods given away have no VAT either way.
      const key = `${line.price_charged} ${vatable} ${line.item}`;
      if (!known.has(key)) known.set(key, await shop.addItem({ name: line.item, cost: items[line.item]?.cost, price: listPrice(line.price_charged), vatable }));
      lines.push({ item: known.get(key), qty: line.quantity, price: typedPrice(line.price_charged) });
    }
    if (lines.length === 0) continue;
    const { sale: id } = await attempt(async () => shop.sell(lines, { payType: sale.pay_type, customer: sale.pay_type === 'credit' ? await shop.customer() : undefined })) ?? {};
    if (!id) continue;
    shop.names.set(id, sale.sale);
    if (sale.voided) await shop.voidSale(id);
  }
  return shop;
}

/**
 * A stored sale says how much of it had no VAT, not which lines. The items are those that come closest to that amount, and where two choices come as
 * close, those that agree with the sales that hold only goods with VAT or only goods without.
 */
function vatClasses(sales) {
  const isWithoutVat = (sale) => dec(sale.non_vat).eq(sale.total);
  const itemsOf = (list) => new Set(list.flatMap((sale) => sale.lines.map((line) => line.item)));
  const mixed = sales.filter((sale) => !dec(sale.non_vat).isZero() && !isWithoutVat(sale));
  const known = { free: itemsOf(sales.filter((sale) => !dec(sale.non_vat).isZero() && isWithoutVat(sale))), taxed: itemsOf(sales.filter((sale) => dec(sale.non_vat).isZero())) };
  const freeIn = new Map(mixed.map((sale) => [sale, closest(sale, known)]));
  return (sale, item) => (freeIn.has(sale) ? !freeIn.get(sale).includes(item) : dec(sale.non_vat).isZero());
}

function closest({ lines, non_vat: free }, known) {
  const items = [...new Set(lines.map((line) => line.item))].slice(0, 12);
  const worth = (item) => lines.filter((line) => line.item === item).reduce((sum, line) => sum.add(dec(line.quantity).mul(line.price_charged)), dec(0));
  const worths = new Map(items.map((item) => [item, worth(item)]));
  const choices = Array.from({ length: 2 ** items.length }, (none, mask) => items.filter((item, index) => mask & (2 ** index))).map((chosen) => ({
    chosen, off: chosen.reduce((left, item) => left.sub(worths.get(item)), dec(free)).abs(), against: items.filter((item) => (chosen.includes(item) ? known.taxed : known.free).has(item)).length,
  }));
  return choices.reduce((best, choice) => ((choice.off.cmp(best.off) || choice.against - best.against) < 0 ? choice : best)).chosen;
}

const shiftsOn = (shop, day) => Promise.all([...shop.shifts.values()].filter((row) => row.day === day).map(async (row) => ({ ...row, report: await shiftReport(shop.store, { shift: row.shift }) })));
const paidBy = (rows, means) => rows.find((row) => row.means === means)?.net ?? 0;

async function posXReading(input) {
  const { reading_date: day, cashier } = input;
  const shop = await keyedIn(input);
  const own = (await salesByCashier(shop.store, { from: day, to: day })).rows.find((row) => row.name === cashier);
  const answer = (suite) => compared('pos_x_reading', input, suite);
  if (!own) return answer({ report_shows: BLANK });
  const { lines } = await soldIn(shop.store, { from: day, to: day });
  const split = vatSummary(lines.filter((line) => line.sale.Cashier === own.cashier));
  const [past, sofar] = await Promise.all([addDays(day, -1), day].map((to) => salesByDay(shop.store, { from: START, to })));
  return answer({
    gross_sales: money(own.total), tax: money(own.vat), net_sales: money(own.net), non_vat: money(split.exempt), transactions: count(own.sales), customers: count(own.customers), vat_line: money(split.vat),
    previous_reading: money(past.total.net), running_total: money(sofar.total.net),
  });
}

/** `figures` are the totals of a report, and `more` its cash, its sales on account, and how many sales and customers there were. */
const status = (figures, more) => ({
  gross_sales: money(figures.total), total_tax: money(figures.vat), net_sales: money(figures.net), total_cost: money(figures.cost), gross_profit: money(figures.profit),
  cash_sales_line: money(more.cash), total_charge: money(more.charged), sales_count: count(more.sales), customers: count(more.customers),
});

async function posDailyStatus(input) {
  const shop = await keyedIn(input);
  const day = await dayReport(shop.store, { date: input.report_date });
  const suite = day.counts.sales === 0 ? { report_shows: BLANK } : status(day, { cash: paidBy(day.byMeans, 'Cash'), charged: day.account.added, ...day.counts });
  return compared('pos_daily_sales_status_report', input, suite);
}

async function posCashierStatus(input) {
  const { report_date: day, cashier } = input;
  const shop = await keyedIn(input);
  const answer = (suite) => compared('pos_cashier_sales_status_report', input, suite);
  const own = (await salesByCashier(shop.store, { from: day, to: day })).rows.find((row) => row.name === cashier);
  if (!own) return answer({ report_shows: BLANK });
  const { report } = (await shiftsOn(shop, day)).find((row) => row.cashier === cashier);
  return answer(status(own, { cash: paidBy(report.byMeans, 'Cash'), charged: paidBy(report.byMeans, 'OnCredit'), sales: own.sales, customers: own.customers }));
}

async function posSalesPerCashier(input) {
  const shop = await keyedIn(input);
  const { rows } = await salesByCashier(shop.store, { from: input.from_date, to: input.to_date });
  return compared('pos_sales_per_cashier_report', input, {
    rows: rows.map((row) => ({ cashier: row.name, transactions: count(row.sales), sales: money(row.total), tax: money(row.vat), net_sales: money(row.net) })),
  });
}

async function posPaymentTypes(input) {
  const shop = await keyedIn(input);
  const shifts = await shiftsOn(shop, input.report_date);
  const rows = shifts.flatMap(({ cashier, report }) => report.byMeans.map((row) => ({ pay_type: payTypeOf(row.means), cashier, total: money(row.net) })));
  return compared('pos_payment_type_report', input, { rows });
}

async function posTransactionList(input) {
  const shop = await keyedIn(input);
  const range = { from: input.report_date, to: input.report_date };
  const [{ sales }, { total }] = await Promise.all([soldIn(shop.store, range), salesByDay(shop.store, range)]);
  return compared('pos_transaction_list_report', input, {
    rows: sales.map((sale) => ({ sale: shop.names.get(sale.id), amount: money(sale.Total) })), rows_shown: count(total.sales), total: money(total.total),
  });
}

async function posProductSales(input) {
  const shop = await keyedIn(input);
  const { rows, total } = await salesByItem(shop.store, { from: input.report_date, to: input.report_date, byPrice: true });
  const share = (margin) => (margin === null ? BLANK : money(dec(margin).mul(100)));
  return compared('pos_product_sales_report', input, {
    rows: rows.map((row) => ({
      item: row.name, price: money(row.price), quantity: money(row.qty), cost_total: money(row.cost), sales_total: money(row.total), profit: money(row.profit), gross_profit_percent: share(row.margin),
    })),
    total_quantity: null, total_sales: money(total.total), overall_margin_ratio: total.margin === null ? BLANK : money(total.margin),
  });
}

async function posCreditCharges(input) {
  const shop = await keyedIn(input);
  const { rows } = await receivables(shop.store, { date: shop.day });
  const open = rows.flatMap((row) => row.sales);
  return compared('pos_credit_charge_report', input, { rows: open.map((sale) => ({ sale: shop.names.get(sale.id), amount: money(sale.owed) })), rows_shown: count(open.length) });
}

// Purchasing and stock.

const paper = ({ total, lines, printed }) => ({
  accepted: 'yes', screen_total: money(total), saved_quantities: lines.map((line) => money(line.qty)), printed_line_totals: lines.map((line) => money(line.total)), printed_total: money(printed),
});

/** Keys in the lines with `save`, which gives the figures of the paper, or null when the suite refuses them. */
async function documentOf(calc, input, save) {
  const { lines } = input;
  const shop = await Shop.open();
  const items = new Map();
  const keyOf = ({ item, cost }) => `${cost} ${item}`;
  // The list takes no cost below zero. It stands on the paper alone, and the command for the paper refuses it.
  const listed = ({ cost }) => (isBelowZero(cost) ? {} : { cost, price: listPrice(cost) });
  for (const line of lines) if (!items.has(keyOf(line))) items.set(keyOf(line), await shop.addItem({ name: line.item, ...listed(line) }));
  const saved = await attempt(() => save(shop, lines.map((line) => ({ ...line, item: items.get(keyOf(line)) }))));
  return saved ? compared(calc, input, paper(saved)) : compared(calc, input, { accepted: 'no' }, { refused: refusal(lines) });
}

const asBought = (lines) => lines.map((line) => ({ item: line.item, qty: line.quantity, unitCost: line.cost }));

async function ordered(shop, lines) {
  const { total } = await shop.order(lines);
  const [order] = (await purchaseOrders(shop.store)).rows;
  return { total, lines: order.lines.map((line) => ({ qty: line.Qty, total: line.LineTotal })), printed: order.total };
}

async function received(shop, lines) {
  const { id, total } = await shop.receive(lines);
  const saved = (await listAll(shop.store, 'receiptLine', { where: { Receipt: id } })).reverse();
  const bought = await purchasesBySupplier(shop.store, { from: shop.day, to: shop.day });
  return { total, lines: saved.map((line) => ({ qty: line.Qty, total: line.LineTotal })), printed: bought.total.total };
}

/** The amount on the order is the price the customer is charged, so it is typed as the price of the line. */
async function soldOnAccount(shop, lines) {
  await shop.openShift();
  const { sale, total } = await shop.sell(lines.map((line) => ({ item: line.item, qty: line.quantity, price: isBelowZero(line.cost) ? line.cost : typedPrice(line.cost) })), { payType: 'credit', customer: await shop.customer() });
  const slip = await ticket(shop.store, { sale });
  return { total, lines: slip.lines, printed: slip.totals.total };
}

const purchaseOrder = (input) => documentOf('biz_purchase_order', input, (shop, lines) => ordered(shop, asBought(lines)));
const receivingReport = (input) => documentOf('biz_receiving_report', input, (shop, lines) => received(shop, asBought(lines)));
const salesOrder = (input) => documentOf('biz_sales_order', input, soldOnAccount);

/** The movements of the input made one after another. Gives the shop with `ids`, the items by name. */
async function withMovements({ items, movements }) {
  const shop = await Shop.open();
  await shop.openShift();
  shop.ids = new Map();
  for (const { item, cost } of items) shop.ids.set(item, await shop.addItem({ name: item, cost, price: 1, tracked: true, reorderLevel: ALWAYS_LISTED }));
  const doing = {
    adjustment: (item, qty) => shop.do(adjustStock, { reason: 'Correction', lines: [{ item, qty: number(qty) }] }), received: (item, qty) => shop.receiveAgainstOrders(item, qty),
    purchase_order: (item, qty) => shop.order([{ item, qty }]), sold: (item, qty) => shop.sell([{ item, qty }]),
  };
  for (const { kind, item, quantity } of movements) await attempt(() => doing[kind](shop.ids.get(item), quantity));
  return shop;
}

/** Each count is typed on the day after the movements, so the adjustments of that day are the changes. */
async function stockAdjustment(input) {
  const shop = await withMovements(input);
  shop.at(addDays(shop.day, 1));
  const onHand = new Map();
  for (const [name, item] of shop.ids) {
    onHand.set(name, (await shop.inStock(item)).qty);
    const typed = input.typed_quantity[name];
    if (!isMissing(typed)) await attempt(() => shop.do(adjustStock, { reason: 'Correction', lines: [{ item, newQty: typed }] }));
  }
  const { rows, total } = await adjustments(shop.store, { from: shop.day, to: shop.day });
  const after = [];
  for (const [name, item] of shop.ids) after.push({ item: name, on_hand: money((await shop.inStock(item)).qty) });
  return compared('biz_stock_adjustment', input, {
    changes: rows.map((row) => ({ item: row.name, current_shown: money(onHand.get(row.name)), change: money(row.qty) })), adjustment_value: money(total), inventory_list_after: after,
  });
}

async function inventoryReport(input) {
  const shop = await withMovements(input);
  const listed = new Map((await reorder(shop.store)).rows.map((row) => [row.item, row]));
  const rows = [];
  for (const [name, item] of shop.ids) {
    const { qty, onOrder, expected } = listed.get(item);
    rows.push({ item: name, on_hand: money(qty), on_order: money(onOrder), expected: money(expected), value: money((await shop.inStock(item)).value) });
  }
  return compared('biz_inventory_report', input, { rows });
}

async function supplierBalances(input) {
  const shop = await Shop.open();
  const [suppliers, items] = [new Map(), new Map()];
  for (const { kind, supplier, lines } of input.transactions) {
    if (!suppliers.has(supplier)) suppliers.set(supplier, await shop.add('supplier', { Name: supplier }));
    for (const { item, cost } of lines) if (!items.has(item)) items.set(item, await shop.addItem({ name: item, cost }));
    const wanted = asBought(lines.map((line) => ({ ...line, item: items.get(line.item) })));
    await attempt(() => (kind === 'received' ? shop.receive(wanted, { supplier: suppliers.get(supplier) }) : shop.order(wanted, suppliers.get(supplier))));
  }
  const bought = (await purchasesBySupplier(shop.store, { from: shop.day, to: shop.day })).rows;
  const rows = [];
  for (const [name, id] of suppliers) {
    const { closing } = await supplierStatement(shop.store, { supplier: id });
    rows.push({ supplier: name, purchase_cost: null, received_cost: money(bought.find((row) => row.supplier === id)?.received ?? 0), balance: money(closing) });
  }
  return compared('biz_supplier_balance_report', input, { rows });
}

async function typedOrder(input) {
  const shop = await Shop.open();
  const item = await shop.addItem({ name: 'Goods' });
  const saved = await attempt(() => ordered(shop, input.lines.map((line) => ({ item, qty: line.quantity_typed, unitCost: line.unit_price }))));
  if (!saved) return compared('suite_purchase_order', input, {}, { refused: whyRefused(input.lines) });
  return compared('suite_purchase_order', input, { quantities_used: saved.lines.map((line) => (hasTwoDecimals(line.qty) ? money(line.qty) : count(line.qty))), total_amount: money(saved.printed) });
}

function whyRefused(lines) {
  if (lines.length === 0) return 'nothingToSave';
  const typed = lines.map(({ quantity_typed: text }) => String(text ?? '').replaceAll(',', '').trim().replace(/^([\d.]+)-$/, '-$1'));
  if (!typed.every((text) => /^-?\d*\.?\d+$/.test(text))) return 'numberOnly';
  return refusal(typed.map((quantity) => ({ quantity })));
}

export const SHOP = {
  pos_line: posLine, pos_sale: posSale, pos_credit_limit: posCreditLimit, pos_stock_balance: posStockBalance, pos_unit_conversion: posUnitConversion, pos_markup_price: posMarkupPrice,
  pos_x_reading: posXReading, pos_daily_sales_status_report: posDailyStatus, pos_cashier_sales_status_report: posCashierStatus, pos_sales_per_cashier_report: posSalesPerCashier,
  pos_payment_type_report: posPaymentTypes, pos_transaction_list_report: posTransactionList, pos_product_sales_report: posProductSales, pos_credit_charge_report: posCreditCharges,
  biz_purchase_order: purchaseOrder, biz_receiving_report: receivingReport, biz_sales_order: salesOrder, biz_stock_adjustment: stockAdjustment, biz_inventory_report: inventoryReport,
  biz_supplier_balance_report: supplierBalances, suite_purchase_order: typedOrder,
};
