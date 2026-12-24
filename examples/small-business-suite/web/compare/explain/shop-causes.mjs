// Finds why a figure of the earlier method differs from the suite's. The earlier method is worked again with its faults left out, one at a time and
// then together; the smallest set that gives the suite's figure is the cause. When it takes two, both are named: 'qtyKept+priceKept'.
import { dec } from '../../engine/decimal.mjs';
import { REASON_TEXTS } from './shop-reasons.mjs';

const TICKET = ['seniorAllGoods', 'seniorVatOut', 'exactHalf', 'grossRounded'];
const TICKET_VAT = ['seniorAllGoods', 'seniorExempt', 'exactHalf', 'grossRounded', 'vatFromCharged'];
const STORED = ['aboveZero', 'amountFromLines'];
const STORED_VAT = [...STORED, 'vatPerLine'];
const STATUS_TAX = [...STORED, 'vatOfLines'];
const GOODS_COST = ['aboveZero', 'qtyKept', 'costKept', 'costPerLine'];
const STATUS = {
  all: STORED, total_tax: STATUS_TAX, net_sales: STATUS_TAX, total_cost: GOODS_COST, gross_profit: ['amountFromLines', 'vatOfLines', ...GOODS_COST], cash_sales_line: [...STORED, 'cashIsCash'],
  total_charge: [...STORED, 'zeroNotBlank', 'ownCharges'], sales_count: ['aboveZero'], customers: ['aboveZero'],
};
const PAPER = { all: ['qtyKept', 'linesAddUp', 'zeroLineLeftOut'] };
const MOVEMENTS = ['qtyKept', 'refusedMovement'];

/** What can make each field differ. `all` stands for every field without a list of its own. */
export const CAUSES = {
  pos_line: { unit_price: ['seniorVatOut', 'exactHalf'], line_vat: TICKET_VAT.slice(1), line_total: TICKET.slice(1) },
  pos_sale: {
    all: TICKET, vat: TICKET_VAT, vatable_sales: [...TICKET_VAT, 'vatSplitAddsUp'], non_vat_sales: [...TICKET, 'seniorExempt'], receipt_unit_prices: ['slipShowsDiscount', 'priceKept', 'slipPriceInFull'],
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
  pos_payment_type_report: { all: STORED },
  pos_transaction_list_report: { all: STORED },
  pos_product_sales_report: {
    rows: ['profitAfterVat', 'amountFromLines', ...GOODS_COST], total_quantity: ['noMixedQuantity'], total_sales: ['aboveZero', 'qtyKept', 'amountFromLines'],
    overall_margin_ratio: ['profitAfterVat', 'marginOnSales', 'amountFromLines', ...GOODS_COST],
  },
  pos_credit_charge_report: { all: [...STORED, 'onlyWhatIsOwed'] },
  biz_purchase_order: PAPER,
  biz_receiving_report: PAPER,
  biz_sales_order: PAPER,
  biz_stock_adjustment: { all: ['onHandOnly', 'onlyCountedItems', ...MOVEMENTS], adjustment_value: ['onHandOnly', 'onlyCountedItems', ...MOVEMENTS, 'valueKept'] },
  biz_inventory_report: { all: ['valueOnHand', 'ordersMatched', ...MOVEMENTS, 'valueKept'] },
  biz_supplier_balance_report: { all: ['owedNotOrdered', 'qtyKept', 'linesAddUp', 'aboveZero'] },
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

/** One cause has its own sentence; several together have the sentence of each. */
export const SHOP_REASONS = { ...REASON_TEXTS };
for (const causes of new Set(Object.values(CAUSES).flatMap(Object.values))) {
  for (const chosen of choicesOf(causes)) {
    const parts = idOf(chosen).split('+').map((id) => REASON_TEXTS[id]);
    SHOP_REASONS[idOf(chosen)] ??= { text: parts.map((part) => part.text).join(' '), right: parts.some((part) => part.right === 'ask') ? 'ask' : 'suite' };
  }
}

/** The reason for one field. `work(off)` is the earlier method without the faults in `off`, and `agrees` compares its figure with the suite's. */
export function causeOf(causes, work, agrees) {
  const found = choicesOf(causes).find((chosen) => agrees(work(new Set(chosen))));
  return found ? idOf(found) : 'causeNotFound';
}

const isAboveZero = (line) => dec(line.quantity).cmp(0) > 0;
const add = (lines, field) => lines.reduce((sum, line) => sum.add(line[field]), dec(0));

/** Stored sales with their totals or VAT worked out from their lines again, and without what the suite refuses, as far as `off` asks for it. */
export function restated(sales, isTaxed, off) {
  return sales.map((sale) => {
    const lines = sale.lines.map((line) => {
      const amount = dec(line.quantity).mul(line.price_charged).round(2);
      return { ...line, amount, vat: isTaxed(line.item) ? amount.sub(amount.div('1.12')).round(2) : dec(0), free: isTaxed(line.item) ? dec(0) : amount };
    });
    const [kept, refused] = [lines.filter(isAboveZero), lines.filter((line) => !isAboveZero(line))];
    const used = off.has('aboveZero') ? kept : lines;
    if (used.length === 0 && lines.length > 0) return null;
    const figure = (stored, field, isRemade) => (isRemade ? add(used, field) : off.has('aboveZero') ? dec(stored).sub(add(refused, field)) : stored);
    const isVatRemade = off.has('vatPerLine') || off.has('vatOfLines');
    return { ...sale, lines: used, total: figure(sale.total, 'amount', off.has('amountFromLines')), non_vat: figure(sale.non_vat, 'free', off.has('amountFromLines')), vat: figure(sale.vat, 'vat', isVatRemade) };
  }).filter(Boolean);
}
