// Each calculation of the till, purchasing and stock, done twice from the same facts: by the earlier method, and by the suite's own commands and
// reports in a small shop made for it. `why` names the reason for each field that can differ.
import { dec } from '../../engine/decimal.mjs';
import { listAll } from '../../parts/inventory/commands/common.mjs';
import { adjustStock } from '../../parts/inventory/commands.mjs';
import { adjustments, purchaseOrders, purchasesBySupplier, reorder, supplierStatement } from '../../parts/inventory/reports.mjs';
import { collect, quote } from '../../parts/pos/commands.mjs';
import { customerCredit, dayReport, receivables, salesByCashier, salesByDay, salesByItem, shiftReport, ticket } from '../../parts/pos/reports.mjs';
import { soldIn, vatSummary } from '../../parts/pos/reports/sales.mjs';
import { addDays } from '../../shell/dates.mjs';
import * as before from '../earlier/shop.mjs';
import { Shop, attempt, number, payTypeOf } from './shop-desk.mjs';

export { SHOP_REASONS } from './shop-reasons.mjs';

const START = '0000-01-01';
/** The reorder report lists an item at or below this level, so with it every item is listed. */
const ALWAYS_LISTED = 1e9;
const BLANK = 'blank';
const money = (value) => dec(value).toFixed(2);
const count = (value) => String(value);
const isMissing = (value) => value === null || value === undefined;
/** Rows may come in any order; a plain list follows the lines of the input. */
const same = (a, b) => {
  const plain = (value) => (typeof value?.[0] === 'object' ? value.map((row) => JSON.stringify(row)).sort() : value);
  return JSON.stringify(plain(a)) === JSON.stringify(plain(b));
};

/** `why` is { field: reasonId }, and `why.all` stands for every field it does not name. A field the suite gives no figure for becomes null. */
function compared(earlier, suite, why) {
  const answer = { ...Object.fromEntries(Object.keys(earlier).map((field) => [field, null])), ...suite };
  const differing = Object.keys(answer).filter((field) => isMissing(answer[field]) || !same(earlier[field], answer[field]));
  return { earlier, suite: answer, reasons: Object.fromEntries(differing.map((field) => [field, why[field] ?? why.all])) };
}

// The till.

const SENIOR = { kind: 'Senior', id: 'sample', name: 'Sample' };
const isAboveZero = (row) => dec(row.quantity).cmp(0) > 0;
const refusal = (rows) => (rows.length === 0 ? 'nothingToSave' : rows.every(isAboveZero) ? 'qtyKept' : 'aboveZero');

/** The lines of a ticket, each with an item of its own, and what they would come to. A ticket the suite refuses has no `priced`. */
async function tillWith(lines, { senior_box_ticked: ticked, vat_rate: vatRate, senior_pwd_rate: seniorRate }) {
  const shop = await Shop.open({ vatRate, seniorRate });
  await shop.openShift();
  const discount = ticked ? SENIOR : undefined;
  const basket = [];
  for (const row of lines) basket.push({ item: await shop.addItem({ name: row.item, price: row.price, vatable: row.vatable, senior: row.senior_discountable }), qty: row.quantity });
  const price = (wanted) => quote(shop.store, { lines: wanted, discount }, { now: shop.now, businessDate: shop.day });
  return { shop, basket, discount, price, priced: await attempt(() => price(basket)) };
}

async function posLine(input) {
  const { basket: [wanted], price, priced } = await tillWith([input.line], input);
  const earlier = before.posLine(input);
  if (!priced) return compared(earlier, {}, { all: refusal([input.line]) });
  const [line] = priced.lines;
  const [one] = (await price([{ ...wanted, qty: 1 }])).lines;
  const isSenior = input.senior_box_ticked && input.line.senior_discountable && input.line.vatable;
  return compared(earlier, { unit_price: money(one.LineTotal), line_vat: money(line.VatAmount), line_total: money(line.LineTotal) }, { all: isSenior ? 'seniorVatOut' : 'exactHalf' });
}

async function posSale(input) {
  const { shop, basket, discount, priced } = await tillWith(input.lines, input);
  const earlier = before.posSale(input);
  if (!priced) return compared(earlier, { accepted: 'no' }, { all: refusal(input.lines) });
  const split = vatSummary(priced.lines);
  const sold = await attempt(() => shop.sell(basket, { discount, payments: [{ method: 'Cash', tendered: number(input.tendered) }] }));
  const suite = {
    total_due: money(priced.totals.total), vatable_sales: money(split.vatable), vat: money(split.vat), non_vat_sales: money(split.exempt), accepted: sold ? 'yes' : 'no', ...(sold && await slipOf(shop, sold.sale)),
  };
  return compared(earlier, suite, whySale(input));
}

async function slipOf(shop, sale) {
  const [slip, day] = [await ticket(shop.store, { sale }), await salesByDay(shop.store, { from: shop.day, to: shop.day })];
  return {
    line_totals: slip.lines.map((line) => money(line.total)), change: money(slip.change), receipt_unit_prices: slip.lines.map((line) => money(line.price)), receipt_line_amounts: slip.lines.map((line) => money(line.total)),
    item_count: money(slip.items), sales_list_amount: money(day.total.total),
  };
}

function whySale({ lines, senior_box_ticked: ticked }) {
  const discounted = lines.filter((row) => ticked && row.senior_discountable);
  if (discounted.length === 0) return { all: 'exactHalf', vatable_sales: 'vatSplitAddsUp', receipt_line_amounts: 'qtyKept', item_count: 'qtyKept', sales_list_amount: 'qtyKept' };
  const all = discounted.some((row) => row.scanned_after_senior_box) ? 'seniorAllGoods' : 'seniorVatOut';
  return { all, vatable_sales: 'seniorExempt', vat: 'seniorExempt', non_vat_sales: 'seniorExempt', receipt_unit_prices: 'slipShowsDiscount', item_count: 'qtyKept' };
}

async function posCreditLimit(input) {
  const shop = await Shop.open();
  await shop.openShift();
  const customer = await shop.customer({ CreditLimit: number(input.credit_limit) });
  const item = await shop.addItem({ name: 'Goods' });
  for (const row of input.credit_sales_oldest_first) {
    const { sale, onAccount } = await shop.sell([{ item, qty: 1, price: row.total }], { payType: 'credit', customer });
    if (row.paid && onAccount > 0) await shop.do(collect, { sale, method: 'Cash' });
    if (row.voided) await shop.voidSale(sale);
  }
  const { left } = await customerCredit(shop.store, { customer });
  const isFreed = input.credit_sales_oldest_first.some((row) => row.voided && !row.paid);
  return compared(before.creditLimit(input), { credit_left: money(left) }, { all: isFreed ? 'voidFreesCredit' : 'exactCredit' });
}

async function posStockBalance(input) {
  const { opening_quantity: opening, events } = input;
  const shop = await Shop.open();
  await shop.openShift();
  const item = await shop.addItem({ name: 'Goods', cost: 1, tracked: true });
  const sold = [];
  const sell = async (quantity) => sold.push({ quantity: dec(quantity), sale: (await shop.sell([{ item, qty: quantity, price: 1 }])).sale });
  const voided = events.filter((event, index) => event.what === 'sale_voided' && !soldBefore(events, index));
  for (const { quantity } of voided) await sell(quantity);
  await shop.countAs(item, opening);

  const doing = {
    stock_loaded: (qty) => shop.receive([{ item, qty }]), sold: sell, counted_and_set_to: (qty) => shop.countAs(item, qty),
    sale_voided: (qty) => shop.voidSale(sold.splice(sold.findLastIndex((row) => row.quantity.eq(qty)), 1)[0].sale),
  };
  const after = [];
  let isRefused = false;
  for (const { what, quantity } of events) {
    isRefused = !(await attempt(async () => { await doing[what](quantity); return true; })) || isRefused;
    after.push(money((await shop.inStock(item)).qty));
  }
  const all = events.some((event) => event.what === 'sale_voided') ? 'voidReturnsGoods' : isRefused ? 'refusedMovement' : 'qtyKept';
  return compared(before.stockBalance(input), { quantity_after_each_event: after, quantity_on_hand: money((await shop.inStock(item)).qty) }, { all });
}

/** Whether the sale voided here is one of the events, and not one made before the first of them. */
function soldBefore(events, index) {
  const of = (what) => events.slice(0, index).filter((event) => event.what === what && dec(event.quantity).eq(events[index].quantity)).length;
  return of('sold') > of('sale_voided');
}

const posUnitConversion = async (input) => compared(before.unitConversion(input), {}, { all: 'oneStockCount' });
const posMarkupPrice = async (input) => compared(before.markupPrice(input), {}, { all: 'priceIsTyped' });

// The till reports.

/** The sales of the input keyed in at the till on their own day by their own cashier, at the prices charged. */
async function keyedIn({ items = {}, sales }) {
  const inOrder = [...sales].sort((a, b) => (a.sold_at < b.sold_at ? -1 : a.sold_at > b.sold_at ? 1 : 0));
  const shop = await Shop.open();
  const customer = await shop.customer();
  const taxed = vatClasses(sales);
  const known = new Map();
  shop.names = new Map();
  for (const sale of inOrder) {
    shop.at(...sale.sold_at.split(' '));
    await shop.openShift(sale.cashier);
    const lines = [];
    for (const line of sale.lines.filter(isAboveZero)) {
      if (!known.has(line.item)) known.set(line.item, await shop.addItem({ name: line.item, cost: items[line.item]?.cost, vatable: taxed(line.item) }));
      lines.push({ item: known.get(line.item), qty: line.quantity, price: line.price_charged });
    }
    if (lines.length === 0) continue;
    const { sale: id } = await shop.sell(lines, { payType: sale.pay_type, customer: sale.pay_type === 'credit' ? customer : undefined });
    shop.names.set(id, sale.sale);
    if (sale.voided) await shop.voidSale(id);
  }
  return shop;
}

/** A stored sale says how much of it had no VAT, not which lines. The items are those that come closest to that amount. */
function vatClasses(sales) {
  const free = new Set();
  const taxed = new Set();
  const hasVatFree = (sale) => !dec(sale.non_vat).isZero();
  const worth = (line) => dec(line.quantity).mul(line.price_charged);
  for (const sale of sales) if (!hasVatFree(sale)) for (const line of sale.lines) taxed.add(line.item);
  for (const sale of sales.filter(hasVatFree)) {
    const unsure = [...new Set(sale.lines.map((line) => line.item))].filter((item) => !taxed.has(item) && !free.has(item)).slice(0, 12);
    const off = (chosen) => sale.lines.filter((line) => free.has(line.item) || chosen.includes(line.item)).reduce((left, line) => left.sub(worth(line)), dec(sale.non_vat)).abs();
    let best = [];
    for (let mask = 1; mask < 2 ** unsure.length; mask++) {
      const chosen = unsure.filter((item, index) => mask & (2 ** index));
      if (off(chosen).cmp(off(best)) < 0) best = chosen;
    }
    for (const item of best) free.add(item);
  }
  return (item) => !free.has(item);
}

const shiftsOn = (shop, day) => Promise.all([...shop.shifts.values()].filter((row) => row.day === day).map(async (row) => ({ ...row, report: await shiftReport(shop.store, { shift: row.shift }) })));
const paidBy = (rows, means) => rows.find((row) => row.means === means)?.net ?? 0;

async function posXReading(input) {
  const { reading_date: day, cashier } = input;
  const shop = await keyedIn(input);
  const earlier = before.xReading(input);
  const own = (await salesByCashier(shop.store, { from: day, to: day })).rows.find((row) => row.name === cashier);
  if (!own) return compared(earlier, { report_shows: BLANK }, {});
  const { lines } = await soldIn(shop.store, { from: day, to: day });
  const split = vatSummary(lines.filter((line) => line.sale.Cashier === own.cashier));
  const [past, sofar] = await Promise.all([addDays(day, -1), day].map((to) => salesByDay(shop.store, { from: START, to })));
  return compared(earlier, {
    gross_sales: money(own.total), tax: money(own.vat), net_sales: money(own.net), non_vat: money(split.exempt), transactions: count(own.sales), customers: null, vat_line: money(split.vat),
    previous_reading: money(past.total.net), running_total: money(sofar.total.net),
  }, {
    all: 'amountFromLines', customers: 'noCustomerCount', vat_line: 'vatFigure', ...(earlier.previous_reading === BLANK && { previous_reading: 'zeroNotBlank', running_total: 'zeroNotBlank' }),
  });
}

/** `figures` are the totals of a report, and `more` its cash, its sales on account and how many sales there were. */
const status = (figures, more) => ({
  gross_sales: money(figures.total), total_tax: money(figures.vat), net_sales: money(figures.net), total_cost: money(figures.cost), gross_profit: money(figures.profit),
  cash_sales_line: money(more.cash), total_charge: money(more.charged), sales_count: count(more.sales), customers: null,
});
const WHY_STATUS = {
  all: 'amountFromLines', total_tax: 'vatOfLines', net_sales: 'vatOfLines', gross_profit: 'vatOfLines', cash_sales_line: 'cashIsCash', total_charge: 'zeroNotBlank', customers: 'noCustomerCount',
};

async function posDailyStatus(input) {
  const shop = await keyedIn(input);
  const day = await dayReport(shop.store, { date: input.report_date });
  const suite = day.counts.sales === 0 ? { report_shows: BLANK } : status(day, { cash: paidBy(day.byMeans, 'Cash'), charged: day.account.added, sales: day.counts.sales });
  return compared(before.dailyStatus(input), suite, WHY_STATUS);
}

async function posCashierStatus(input) {
  const { report_date: day, cashier } = input;
  const shop = await keyedIn(input);
  const earlier = before.cashierStatus(input);
  const own = (await salesByCashier(shop.store, { from: day, to: day })).rows.find((row) => row.name === cashier);
  if (!own) return compared(earlier, { report_shows: BLANK }, {});
  const { report } = (await shiftsOn(shop, day)).find((row) => row.cashier === cashier);
  return compared(earlier, status(own, { cash: paidBy(report.byMeans, 'Cash'), charged: paidBy(report.byMeans, 'OnCredit'), sales: own.sales }), {
    ...WHY_STATUS, total_charge: earlier.total_charge === BLANK ? 'zeroNotBlank' : 'ownCharges',
  });
}

async function posSalesPerCashier(input) {
  const shop = await keyedIn(input);
  const { rows } = await salesByCashier(shop.store, { from: input.from_date, to: input.to_date });
  return compared(before.salesPerCashier(input), {
    rows: rows.map((row) => ({ cashier: row.name, transactions: count(row.sales), sales: money(row.total), tax: money(row.vat), net_sales: money(row.net) })),
  }, { all: 'amountFromLines' });
}

async function posPaymentTypes(input) {
  const shop = await keyedIn(input);
  const shifts = await shiftsOn(shop, input.report_date);
  const rows = shifts.flatMap(({ cashier, report }) => report.byMeans.map((row) => ({ pay_type: payTypeOf(row.means), cashier, total: money(row.net) })));
  return compared(before.paymentTypes(input), { rows }, { all: 'amountFromLines' });
}

async function posTransactionList(input) {
  const shop = await keyedIn(input);
  const range = { from: input.report_date, to: input.report_date };
  const [{ sales }, { total }] = await Promise.all([soldIn(shop.store, range), salesByDay(shop.store, range)]);
  return compared(before.transactionList(input), {
    rows: sales.map((sale) => ({ sale: shop.names.get(sale.id), amount: money(sale.Total) })), rows_shown: count(total.sales), total: money(total.total),
  }, { all: 'amountFromLines' });
}

async function posProductSales(input) {
  const shop = await keyedIn(input);
  const { rows, total } = await salesByItem(shop.store, { from: input.report_date, to: input.report_date });
  const share = (margin) => (margin === null ? BLANK : money(dec(margin).mul(100)));
  return compared(before.productSales(input), {
    rows: rows.map((row) => ({
      item: row.name, price: null, quantity: money(row.qty), cost_total: money(row.cost), sales_total: money(row.total), profit: money(row.profit), gross_profit_percent: share(row.margin),
    })),
    total_quantity: null, total_sales: money(total.total), overall_margin_ratio: total.margin === null ? BLANK : money(total.margin),
  }, { rows: 'itemOnOneRow', total_quantity: 'noMixedQuantity', total_sales: 'amountFromLines', overall_margin_ratio: 'marginOnSales' });
}

async function posCreditCharges(input) {
  const shop = await keyedIn(input);
  const { rows } = await receivables(shop.store, { date: shop.day });
  const open = rows.flatMap((row) => row.sales);
  const hasVoided = input.sales.some((sale) => sale.pay_type === 'credit' && sale.voided);
  return compared(before.creditCharges(input), { rows: open.map((sale) => ({ sale: shop.names.get(sale.id), amount: money(sale.owed) })), rows_shown: count(open.length) }, { all: hasVoided ? 'onlyWhatIsOwed' : 'amountFromLines' });
}

// Purchasing and stock.

const paper = ({ total, lines, printed }) => ({
  accepted: 'yes', screen_total: money(total), saved_quantities: lines.map((line) => money(line.qty)), printed_line_totals: lines.map((line) => money(line.total)), printed_total: money(printed),
});

/** Keys in the lines with `save`, which gives the figures of the paper, or null when the suite refuses them. */
async function documentOf(earlier, { lines }, save) {
  const shop = await Shop.open();
  const items = new Map();
  for (const { item, cost } of lines) if (!items.has(item)) items.set(item, await shop.addItem({ name: item, cost }));
  const saved = await attempt(() => save(shop, lines.map((line) => ({ ...line, item: items.get(line.item) }))));
  if (!saved) return compared(earlier, { accepted: 'no' }, { all: refusal(lines) });
  const isLeftOut = saved.lines.length < lines.length;
  const isCut = lines.some((line) => !dec(line.quantity).eq(dec(line.quantity).round(2)));
  return compared(earlier, paper(saved), { all: isCut ? 'qtyKept' : 'linesAddUp', screen_total: 'linesAddUp', ...(isLeftOut && { saved_quantities: 'zeroLineLeftOut', printed_line_totals: 'zeroLineLeftOut' }) });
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
  const { sale, total } = await shop.sell(lines.map((line) => ({ item: line.item, qty: line.quantity, price: line.cost })), { payType: 'credit', customer: await shop.customer() });
  const slip = await ticket(shop.store, { sale });
  return { total, lines: slip.lines, printed: slip.totals.total };
}

const purchaseOrder = (input) => documentOf(before.order(input), input, (shop, lines) => ordered(shop, asBought(lines)));
const receivingReport = (input) => documentOf(before.receiving(input), input, (shop, lines) => received(shop, asBought(lines)));
const salesOrder = (input) => documentOf(before.order(input), input, soldOnAccount);

/** The movements of the input made one after another. Gives the shop with `ids`, the items by name. */
async function withMovements({ items, movements }) {
  const shop = await Shop.open();
  await shop.openShift();
  shop.ids = new Map();
  for (const { item, cost } of items) shop.ids.set(item, await shop.addItem({ name: item, cost, tracked: true, reorderLevel: ALWAYS_LISTED }));
  const costs = new Map(items.map(({ item, cost }) => [item, cost]));
  const doing = {
    adjustment: (item, qty) => shop.do(adjustStock, { reason: 'Correction', lines: [{ item, qty: number(qty) }] }), received: (item, qty) => shop.receiveAgainstOrders(item, qty),
    purchase_order: (item, qty) => shop.order([{ item, qty }]), sold: (item, qty, cost) => shop.sell([{ item, qty, price: cost }]),
  };
  for (const { kind, item, quantity } of movements) await attempt(() => doing[kind](shop.ids.get(item), quantity, costs.get(item)));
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
  return compared(before.stockAdjustment(input), {
    changes: rows.map((row) => ({ item: row.name, current_shown: money(onHand.get(row.name)), change: money(row.qty) })), adjustment_value: money(total), inventory_list_after: after,
  }, { changes: 'onHandOnly', adjustment_value: 'countValue', inventory_list_after: input.items.every(({ item }) => !isMissing(input.typed_quantity[item])) ? 'onHandOnly' : 'onlyCountedItems' });
}

async function inventoryReport(input) {
  const shop = await withMovements(input);
  const listed = new Map((await reorder(shop.store)).rows.map((row) => [row.item, row]));
  const rows = [];
  for (const [name, item] of shop.ids) {
    const { qty, onOrder, expected } = listed.get(item);
    rows.push({ item: name, on_hand: money(qty), on_order: money(onOrder), expected: money(expected), value: money((await shop.inStock(item)).value) });
  }
  return compared(before.inventoryList(input), { rows }, { all: 'stockAtHand' });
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
  return compared(before.supplierBalances(input), { rows }, { all: 'owedNotOrdered' });
}

async function typedOrder(input) {
  const shop = await Shop.open();
  const item = await shop.addItem({ name: 'Goods' });
  const saved = await attempt(() => ordered(shop, input.lines.map((line) => ({ item, qty: line.quantity_typed, unitCost: line.unit_price }))));
  const earlier = before.typedOrder(input);
  if (!saved) return compared(earlier, {}, { all: whyRefused(input.lines) });
  return compared(earlier, { quantities_used: saved.lines.map((line) => money(line.qty)), total_amount: money(saved.printed) }, { all: 'linesAddUp', quantities_used: 'qtyKept' });
}

function whyRefused(lines) {
  if (lines.length === 0) return 'nothingToSave';
  const isNumber = ({ quantity_typed: text }) => /^\s*-?[\d,]*\.?\d+\s*$/.test(String(text ?? ''));
  return lines.every(isNumber) ? 'aboveZero' : 'numberOnly';
}

export const SHOP = {
  pos_line: posLine, pos_sale: posSale, pos_credit_limit: posCreditLimit, pos_stock_balance: posStockBalance, pos_unit_conversion: posUnitConversion, pos_markup_price: posMarkupPrice,
  pos_x_reading: posXReading, pos_daily_sales_status_report: posDailyStatus, pos_cashier_sales_status_report: posCashierStatus, pos_sales_per_cashier_report: posSalesPerCashier,
  pos_payment_type_report: posPaymentTypes, pos_transaction_list_report: posTransactionList, pos_product_sales_report: posProductSales, pos_credit_charge_report: posCreditCharges,
  biz_purchase_order: purchaseOrder, biz_receiving_report: receivingReport, biz_sales_order: salesOrder, biz_stock_adjustment: stockAdjustment, biz_inventory_report: inventoryReport,
  biz_supplier_balance_report: supplierBalances, suite_purchase_order: typedOrder,
};
