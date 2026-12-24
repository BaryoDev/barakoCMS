// Finds why a figure of the earlier method differs from the suite's. The earlier method is worked again with its faults left out, one at a time and
// then together; the smallest set that gives the suite's figure is the cause. When it takes two, both are named: 'qtyKept+priceKept'.
import { dec } from '../../engine/decimal.mjs';
import { exactly, isUnrounded, rounded } from '../earlier/shop-rounding.mjs';
import { isOverLimit } from '../earlier/shop.mjs';
import { REASON_TEXTS } from './shop-reasons.mjs';

const TICKET = ['priceAsTyped', 'seniorAllGoods', 'seniorVatOut', 'exactHalf', 'grossRounded'];
const TICKET_VAT = ['priceAsTyped', 'seniorAllGoods', 'seniorExempt', 'exactHalf', 'grossRounded', 'vatFromCharged'];
const STORED = ['nothingToSave', 'fourDecimals', 'aboveZero', 'savedPriceCut', 'amountFromLines'];
const STORED_VAT = [...STORED, 'vatPerLine'];
const STATUS_TAX = [...STORED, 'noTaxOnVatFree', 'taxByLine'];
const GOODS_COST = ['nothingToSave', 'fourDecimals', 'aboveZero', 'qtyKept', 'costKept', 'costPerLine'];
const STATUS = {
  all: STORED, total_tax: STATUS_TAX, net_sales: STATUS_TAX, total_cost: GOODS_COST, gross_profit: ['savedPriceCut', 'amountFromLines', 'noTaxOnVatFree', 'taxByLine', ...GOODS_COST], cash_sales_line: [...STORED, 'cashIsCash'],
  total_charge: [...STORED, 'zeroNotBlank', 'ownCharges'], sales_count: ['nothingToSave', 'fourDecimals', 'aboveZero'], customers: ['nothingToSave', 'fourDecimals', 'aboveZero'],
};
const PAPER = { all: ['qtyKept', 'linesAddUp', 'zeroLineLeftOut'], printed_line_totals: ['qtyKept', 'costKept', 'zeroLineLeftOut'], printed_total: ['qtyKept', 'costKept', 'linesAddUp', 'zeroLineLeftOut'] };
const MOVEMENTS = ['qtyKept', 'refusedMovement', 'fourDecimals'];

const without = (cause, causes) => causes.filter((each) => each !== cause);

/** What can make each field differ. `all` stands for every field without a list of its own. */
export const CAUSES = {
  pos_line: { unit_price: ['priceAsTyped', 'seniorVatOut', 'exactHalf'], line_vat: [...without('seniorAllGoods', TICKET_VAT), 'noVatOnVatFree'], line_total: without('seniorAllGoods', TICKET) },
  pos_sale: {
    all: TICKET, accepted: [...TICKET, 'wholeCentavos', 'tenMillion'], vat: TICKET_VAT, vatable_sales: ['notRegistered', ...TICKET_VAT, 'vatSplitAddsUp'], non_vat_sales: ['notRegistered', ...TICKET, 'seniorExempt'], receipt_unit_prices: ['priceAsTyped', 'slipShowsDiscount', 'priceKept', 'slipPriceInFull'],
    receipt_line_amounts: [...TICKET, 'qtyKept', 'priceKept', 'slipAmountInFull'], sales_list_amount: [...TICKET, 'qtyKept', 'priceKept', 'amountFromLines'], item_count: ['qtyKept'],
  },
  pos_credit_limit: { all: ['exactCredit', 'voidFreesCredit'] },
  pos_stock_balance: { all: ['voidReturnsGoods', ...MOVEMENTS] },
  pos_unit_conversion: { all: ['wholePacks', 'packOnHand', 'evenPack', 'qtyKept'] },
  pos_markup_price: { all: ['costFirst', 'markupAboveZero', 'priceRounded'] },
  pos_x_reading: { all: STORED_VAT, gross_sales: STORED, vat_line: [...STORED_VAT, 'vatFigure'], previous_reading: [...STORED_VAT, 'zeroNotBlank'], running_total: [...STORED_VAT, 'firstDayCounts'] },
  pos_daily_sales_status_report: STATUS,
  pos_cashier_sales_status_report: STATUS,
  pos_sales_per_cashier_report: { all: STORED_VAT },
  pos_payment_type_report: { all: [...STORED, 'nothingPaid'] },
  pos_transaction_list_report: { all: STORED },
  pos_product_sales_report: {
    rows: ['profitAfterVat', 'amountFromLines', ...GOODS_COST], total_quantity: ['noMixedQuantity'], total_sales: ['fourDecimals', 'aboveZero', 'qtyKept', 'amountFromLines'],
    overall_margin_ratio: ['profitAfterVat', 'marginOnSales', 'amountFromLines', ...GOODS_COST],
  },
  pos_credit_charge_report: { all: [...STORED, 'onlyWhatIsOwed'] },
  biz_purchase_order: PAPER,
  biz_receiving_report: PAPER,
  biz_sales_order: PAPER,
  biz_stock_adjustment: { all: ['onHandOnly', 'onlyCountedItems', ...MOVEMENTS], adjustment_value: ['onHandOnly', 'onlyCountedItems', ...MOVEMENTS, 'costKept', 'valueKept'] },
  biz_inventory_report: { all: ['valueOnHand', 'ordersMatched', ...MOVEMENTS, 'costKept', 'valueKept'] },
  biz_supplier_balance_report: { all: ['owedNotOrdered', 'qtyKept', 'costKept', 'linesAddUp', 'aboveZero', 'fourDecimals'] },
  suite_purchase_order: { all: ['linesAddUp'] },
};

const ORDER = Object.keys(REASON_TEXTS);
const idOf = (causes) => [...causes].sort((a, b) => ORDER.indexOf(a) - ORDER.indexOf(b)).join('+');

/** Every choice of one or more causes, the smallest choices first. */
function choicesOf(causes) {
  let grown = [[]];
  for (const cause of causes) grown = [...grown, ...grown.map((chosen) => [...chosen, cause])];
  return grown.slice(1).sort((a, b) => a.length - b.length);
}

const saysRounding = (causes) => causes.some((cause) => /\b(round|cut\b)/.test(REASON_TEXTS[cause].text));

const REPORTS = Object.keys(CAUSES).filter((calc) => calc.startsWith('pos_') && (calc.endsWith('report') || calc.endsWith('reading')));
const sets = (calcs) => calcs.flatMap((calc) => Object.values(CAUSES[calc]));

/** What can make this field differ. Only an input that holds a sale above the limit is asked about it, because every cause doubles the work. */
export function causesOf(calc, field, { sales = [] }) {
  const causes = CAUSES[calc][field] ?? CAUSES[calc].all;
  return REPORTS.includes(calc) && sales.some(isTooLarge) ? ['tenMillion', ...causes] : causes;
}

/** One cause has its own sentence; several together have the sentence of each. Causes that do not speak of rounding can have that sentence added. */
export const SHOP_REASONS = { ...REASON_TEXTS };
for (const causes of new Set([...sets(Object.keys(CAUSES)), ...sets(REPORTS).map((causes) => ['tenMillion', ...causes])])) {
  for (const chosen of choicesOf(causes)) {
    for (const named of saysRounding(chosen) ? [chosen] : [chosen, [...chosen, 'partRounding']]) {
      const parts = idOf(named).split('+').map((id) => REASON_TEXTS[id]);
      SHOP_REASONS[idOf(named)] ??= { text: parts.map((part) => part.text).join(' '), right: parts.some((part) => part.right === 'ask') ? 'ask' : 'suite' };
    }
  }
}

/**
 * The reason for one field. `work(off)` is the earlier method without the faults in `off`, and `agrees` compares its figure with the suite's. `figureOf`
 * picks the field out of a working, or is left out when the suite has no figure to compare.
 */
export function causeOf(causes, work, agrees, figureOf) {
  const found = choicesOf(causes).find((chosen) => agrees(work(new Set(chosen))));
  if (!found) return 'causeNotFound';
  const isPartRounding = figureOf && !saysRounding(found) && hasRounding((off) => figureOf(work(off)), found);
  return idOf(isPartRounding ? [...found, 'partRounding'] : found);
}

/** Whether the difference would be a centavo or more larger or smaller with nothing rounded and nothing cut off on either side. */
function hasRounding(work, named) {
  const [earlier, suite] = [new Set(), new Set(named)].map((off) => [cellsOf(work(off)), cellsOf(exactly(() => work(off)))]);
  return [...new Set([...earlier[0].keys(), ...suite[0].keys()])].some((cell) => {
    const [[shown, exact], [other, otherExact]] = [earlier, suite].map((sides) => sides.map((side) => side.get(cell) ?? 0));
    return shown !== other && !dec(shown).sub(other).eq(dec(exact).sub(otherExact).round(2));
  });
}

const NAMES = ['item', 'price', 'sale', 'cashier', 'supplier', 'pay_type'];

/** Every amount in a field by the row and column it is in. */
function cellsOf(field) {
  const cells = new Map();
  const add = (cell, value) => /^-?\d+(\.\d+)?$/.test(value) && cells.set(cell, value);
  for (const [at, row] of Array.isArray(field) ? field.entries() : [['', field]]) {
    if (typeof row !== 'object') add(String(at), row);
    else for (const [column, value] of Object.entries(row)) if (!NAMES.includes(column)) add(`${NAMES.map((name) => (name === 'price' && row.price ? dec(row.price).toFixed(2) : row[name] ?? ''))}|${column}`, value);
  }
  return cells;
}

const isAboveZero = (line) => dec(line.quantity).cmp(0) > 0;
const add = (lines, field) => lines.reduce((sum, line) => sum.add(line[field]), dec(0));

/** A sale the suite refuses because a price in it, or what has to be paid, is above the limit. */
export function isTooLarge({ lines }) {
  const kept = lines.filter(isAboveZero);
  return isOverLimit(...kept.map((line) => line.price_charged), kept.reduce((sum, line) => sum.add(dec(line.quantity).mul(line.price_charged).round(2)), dec(0)));
}

/** Stored sales with their totals or VAT worked out from their lines again, and without what the suite refuses, as far as `off` asks for it. */
export function restated(sales, isTaxed, off) {
  return sales.map((sale) => {
    const lines = sale.lines.map((line) => {
      const amount = rounded(dec(line.quantity).mul(line.price_charged));
      const taxed = isTaxed(sale, line.item);
      return { ...line, amount, vat: taxed ? rounded(amount.sub(amount.div('1.12'))) : dec(0), free: taxed ? dec(0) : amount };
    });
    if (off.has('tenMillion') && isTooLarge(sale)) return null;
    if (off.has('nothingToSave') && lines.length === 0) return null;
    if (off.has('fourDecimals') && lines.some((line) => !dec(line.quantity).eq(dec(line.quantity).round(4)))) return null;
    const [kept, refused] = [lines.filter(isAboveZero), lines.filter((line) => !isAboveZero(line))];
    const used = off.has('aboveZero') ? kept : lines;
    if (used.length === 0 && lines.length > 0) return null;
    const figure = (stored, field, isRemade) => (isRemade ? add(used, field) : off.has('aboveZero') ? dec(stored).sub(add(refused, field)) : stored);
    const isRemade = off.has('amountFromLines') || (off.has('savedPriceCut') && isPriceCut(sale));
    return { ...sale, lines: used, total: figure(sale.total, 'amount', isRemade), non_vat: figure(sale.non_vat, 'free', isRemade), vat: figure(sale.vat, 'vat', off.has('vatPerLine') || isUnrounded()) };
  }).filter(Boolean);
}

/** A senior price was charged with all its decimals and saved with two, which takes less than a centavo off each piece. */
function isPriceCut({ senior_box_ticked: ticked, total, lines }) {
  const short = dec(total).sub(lines.reduce((sum, line) => sum.add(dec(line.quantity).mul(line.price_charged)), dec(0)));
  const pieces = lines.reduce((sum, line) => sum.add(line.quantity), dec(0));
  return ticked && short.cmp(0) > 0 && short.cmp(pieces.add(lines.length).div(100)) < 0;
}
