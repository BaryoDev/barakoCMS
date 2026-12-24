import test from 'node:test';
import assert from 'node:assert/strict';
import { CAUSES, causeOf } from '../web/compare/explain/shop-causes.mjs';
import { REASON_TEXTS } from '../web/compare/explain/shop-reasons.mjs';
import { dec } from '../web/engine/decimal.mjs';
import { exactly } from '../web/compare/earlier/shop-rounding.mjs';
import { EARLIER, SHOP, SHOP_REASONS } from '../web/compare/explain/shop.mjs';

/** Each case is [what it shows, input, what the earlier method gives, what the suite gives, the reasons]. Only the fields named are compared. */
const only = (whole, part) => Object.fromEntries(Object.keys(part).map((field) => [field, whole[field]]));

const EXAMPLES = [];

function covers(calc, wanted, cases) {
  EXAMPLES.push(...cases.map(([, input]) => [calc, input]));
  test(`${calc}: ${wanted} worked examples give the figures of the earlier method and of the suite`, async () => {
    assert.equal(cases.length, wanted);
    for (const [what, input, earlier, suite, reasons = {}] of cases) {
      const before = structuredClone(input);
      const answer = await SHOP[calc](input);
      assert.deepEqual(only(answer.earlier, earlier), earlier, `${what}: earlier`);
      assert.deepEqual(only(answer.suite, suite), suite, `${what}: suite`);
      assert.deepEqual(only(answer.reasons, reasons), reasons, `${what}: reasons`);
      assert.deepEqual(input, before, `${what}: the input was changed`);
      complete(answer, what);
    }
  });
}

function complete({ earlier, suite, reasons }, what) {
  const fields = Object.keys(earlier);
  assert.ok(fields.length > 0, what);
  for (const field of fields) assert.ok(field in suite, `${what}: ${field} is left out`);
  for (const [field, value] of Object.entries(suite)) if (value === null) assert.ok(field in reasons, `${what}: ${field} has no figure and no reason`);
  for (const [field, reason] of Object.entries(reasons)) assert.ok(SHOP_REASONS[reason]?.text.length > 20, `${what}: no reason is written for ${field}`);
}

const RATES = { vat_rate: '0.12', senior_pwd_rate: '0.20' };
const goods = (price, quantity = '1', more = {}) => ({ item: `Item ${price}`, price, quantity, vatable: true, senior_discountable: true, ...more });
const NO_VAT = { vatable: false };

const line = (row, ticked = false) => ({ line: row, senior_box_ticked: ticked, ...RATES });
const priced = (unit_price, line_vat, line_total) => ({ unit_price, line_vat, line_total });
const LINE_DIFFERS = { unit_price: 'seniorVatOut', line_vat: 'seniorExempt', line_total: 'seniorVatOut' };

covers('pos_line', 13, [
  ['a senior at a shop that is not registered for VAT', { ...line(goods('112.00', '2'), true), vat_rate: '0' }, ...Array(2).fill(priced('89.60', '0.00', '179.20'))],
  ['half a centavo of VAT goes up when an item is scanned', line(goods('7.70')), priced('7.70', '0.83', '7.70'), priced('7.70', '0.83', '7.70')],
  ['three of them after the quantity is typed', line(goods('7.70', '3')), priced('7.70', '2.47', '23.10'), priced('7.70', '2.48', '23.10'), { line_vat: 'exactHalf' }],
  ['a lowered price', line(goods('225.00', '2')), priced('225.00', '48.21', '450.00'), priced('225.00', '48.21', '450.00')],
  ['a VAT of exactly 0.375', line(goods('3.50')), { line_vat: '0.38' }, { line_vat: '0.38' }],
  ['half of 2.01', line(goods('2.01', '0.5')), { line_total: '1.00' }, { line_total: '1.01' }, { line_total: 'exactHalf' }],
  ['a senior buys goods with VAT', line(goods('1120.00'), true), priced('896.00', '96.00', '896.00'), priced('800.00', '0.00', '800.00'), LINE_DIFFERS],
  ['a senior buys goods without VAT', line(goods('100.00', '1', NO_VAT), true), priced('80.00', '8.57', '80.00'), priced('80.00', '0.00', '80.00'), { line_vat: 'noVatOnVatFree' }],
  ['three at a price whose VAT is half a centavo', line(goods('45.50', '3')), priced('45.50', '14.62', '136.50'), priced('45.50', '14.63', '136.50'), { line_vat: 'exactHalf' }],
  ['a senior weight whose VAT falls just short of a half', line(goods('11.15', '3.5'), true), priced('8.92', '3.34', '31.22'), { line_vat: '0.00' }],
  ['a senior price that is not a whole centavo', line(goods('12.47', '3'), true), priced('9.98', '3.21', '29.93'), priced('8.91', '0.00', '26.72'), LINE_DIFFERS],
  ['goods that do not allow the discount', line(goods('100.00', '1', { senior_discountable: false }), true), priced('100.00', '10.71', '100.00'), priced('100.00', '10.71', '100.00')],
  ['a quantity below zero', line(goods('45.50', '-2')), priced('45.50', '4.87', '45.50'), priced(null, null, null), { line_total: 'aboveZero' }],
]);

const sale = (lines, tendered, ticked = false) => ({ lines, senior_box_ticked: ticked, tendered, ...RATES });
const split = (total_due, vatable_sales, vat, non_vat_sales) => ({ total_due, vatable_sales, vat, non_vat_sales });

covers('pos_sale', 21, [
  ['a shop that is not registered for VAT', { ...sale([goods('112.00', '2'), goods('50.00', '1', NO_VAT)], '300.00'), vat_rate: '0' }, split('274.00', '224.00', '0.00', '50.00'), { ...split('274.00', '0.00', '0.00', '274.00'), accepted: 'yes', change: '26.00' }, { vatable_sales: 'notRegistered', non_vat_sales: 'notRegistered' }],
  ['a senior at a shop that is not registered for VAT', { ...sale([goods('112.00')], '100.00', true), vat_rate: '0.00' }, split('89.60', '89.60', '0.00', '0.00'), split('89.60', '0.00', '0.00', '89.60'), { non_vat_sales: 'notRegistered' }],
  ['more than ten million', sale([goods('6000000.00', '2')], '12000000.00'), { total_due: '12000000.00', accepted: 'yes' }, { total_due: '12000000.00', accepted: 'no', change: null }, { accepted: 'tenMillion', change: 'tenMillion' }],
  ['one price above ten million', sale([goods('11200000.00')], '11200000.00'), { total_due: '11200000.00', accepted: 'yes' }, { total_due: null, accepted: 'no' }, { total_due: 'tenMillion', accepted: 'tenMillion' }],
  ['a quantity below zero became one', sale([goods('45.50', '-2')], '50.00'), { vat: '4.87', accepted: 'yes', change: '4.50' }, { accepted: 'no', vat: null }, { vat: 'aboveZero' }],
  ['a senior price without VAT that was cut short', sale([goods('12.47', '3', NO_VAT)], '30.00', true), { total_due: '29.93', receipt_line_amounts: ['29.91'] }, { total_due: '29.93', receipt_line_amounts: ['29.93'] }, { receipt_line_amounts: 'priceKept', sales_list_amount: 'priceKept' }],
  ['goods with and without VAT', sale([goods('1120.00'), goods('50.00', '1', NO_VAT)], '1170.00'), split('1170.00', '1000.00', '120.00', '50.00'), split('1170.00', '1000.00', '120.00', '50.00')],
  ['three lines of 5.00', sale([goods('5.00'), goods('5.00'), goods('5.00')], '15.00'), split('15.00', '13.39', '1.62', '0.00'), split('15.00', '13.38', '1.62', '0.00'), { vatable_sales: 'vatSplitAddsUp' }],
  ['the same three on one line', sale([goods('5.00', '3')], '15.00'), split('15.00', '13.39', '1.61', '0.00'), split('15.00', '13.39', '1.61', '0.00')],
  ['the change of a senior sale', sale([goods('1120.00')], '1000.00', true), { ...split('896.00', '800.00', '96.00', '0.00'), change: '104.00', receipt_unit_prices: ['896.00'] },
    { ...split('800.00', '0.00', '0.00', '800.00'), change: '200.00', receipt_unit_prices: ['1120.00'] }, { total_due: 'seniorVatOut', vat: 'seniorExempt', non_vat_sales: 'seniorVatOut+seniorExempt', receipt_unit_prices: 'slipShowsDiscount' }],
  ['one centavo short', sale([goods('896.00')], '895.99'), { accepted: 'no', total_due: '896.00', change: undefined }, { accepted: 'no', total_due: '896.00', change: undefined }],
  ['enough only when the VAT is out', sale([goods('1120.00')], '895.99', true), { accepted: 'no' }, { accepted: 'yes', change: '95.99' }, { accepted: 'seniorVatOut', change: 'seniorVatOut' }],
  ['the slip of a price that is not a whole centavo', sale([goods('12.47', '3')], '50.00', true),
    { total_due: '29.93', vat: '3.21', line_totals: ['29.93'], receipt_unit_prices: ['9.97'], receipt_line_amounts: ['29.91'], sales_list_amount: '29.91' }, { total_due: '26.72', receipt_line_amounts: ['26.72'], sales_list_amount: '26.72' }],
  ['an item scanned after the senior', sale([goods('100.00', '1', { ...NO_VAT, scanned_after_senior_box: true })], '100.00', true), { total_due: '100.00' }, { total_due: '80.00' }, { total_due: 'seniorAllGoods' }],
  ['a lowered price for a senior', sale([goods('1000.00')], '800.00', true), split('800.00', '714.29', '85.71', '0.00'), { total_due: '714.29' }],
  ['an eighth of a kilo', sale([goods('200.00', '0.125')], '25.00'), { total_due: '25.00', receipt_line_amounts: ['24.00'], item_count: '0.12', sales_list_amount: '24.00' },
    { total_due: '25.00', receipt_line_amounts: ['25.00'], item_count: '0.13', sales_list_amount: '25.00' }, { item_count: 'qtyKept', sales_list_amount: 'qtyKept' }],
  ['half a kilo and two pieces', sale([goods('100.00', '0.5'), goods('10.00', '2')], '70.00'), { item_count: '2.50' }, { item_count: '2.50' }],
  ['cheese by weight and something above a thousand', sale([goods('250.00', '0.125'), goods('1350.00')], '1400.00'),
    { ...split('1381.25', '1233.26', '147.99', '0.00'), line_totals: ['31.25', '1350.00'], change: '18.75', receipt_unit_prices: ['250.00', '1350.00'], receipt_line_amounts: ['30.00', '1350.00'], item_count: '1.12', sales_list_amount: '1380.00' },
    { total_due: '1381.25', sales_list_amount: '1381.25' }],
  ['a senior ticket of goods without VAT', sale([goods('50.00', '2', NO_VAT)], '100.00', true), split('80.00', '0.00', '0.00', '80.00'), split('80.00', '0.00', '0.00', '80.00')],
  ['a total of zero', sale([goods('0.00')], '0.00'), { accepted: 'yes', change: '0.00' }, { accepted: 'yes', change: '0.00' }],
  ['a line of zero', sale([goods('10.00', '0'), goods('20.00')], '20.00'), { accepted: 'yes', total_due: '20.00' }, { accepted: 'no', total_due: null }, { accepted: 'aboveZero', total_due: 'aboveZero' }],
]);

const credit = (total, paid = false, voided = false) => ({ total, paid, voided });
covers('pos_credit_limit', 5, [
  ['a credit sale above ten million', { credit_limit: '5000.00', credit_sales_oldest_first: [credit('10000000.01')] }, { credit_left: '-9995000.00' }, { credit_left: null }, { credit_left: 'tenMillion' }],
  ['three sales of 100.50', { credit_limit: '5000.00', credit_sales_oldest_first: [credit('100.50'), credit('100.50'), credit('100.50')] }, { credit_left: '4700.00' }, { credit_left: '4698.50' }, { credit_left: 'exactCredit' }],
  ['a voided sale', { credit_limit: '5000.00', credit_sales_oldest_first: [credit('2000.00'), credit('1000.00', false, true)] }, { credit_left: '2000.00' }, { credit_left: '3000.00' }, { credit_left: 'voidFreesCredit' }],
  ['a paid sale', { credit_limit: '5000.00', credit_sales_oldest_first: [credit('2000.00', true), credit('500.00')] }, { credit_left: '4500.00' }, { credit_left: '4500.00' }],
  ['more owed than the limit', { credit_limit: '100.00', credit_sales_oldest_first: [credit('150.25'), credit('80.00', true, true)] }, { credit_left: '-50.00' }, { credit_left: '-50.25' }],
]);

const stock = (opening_quantity, ...events) => ({ opening_quantity, events: events.map(([what, quantity]) => ({ what, quantity })) });
const after = (...list) => ({ quantity_after_each_event: list, quantity_on_hand: list.at(-1) });
covers('pos_stock_balance', 8, [
  ['every step is cut, so the cuts add up', stock('10.00', ['stock_loaded', '2.555'], ['sold', '0.125'], ['counted_and_set_to', '1.009'], ['sold', '1.125'], ['sale_voided', '1.125']), after('12.55', '12.42', '1.00', '-0.12', '-0.12'), { quantity_on_hand: '1.01' }, { quantity_on_hand: 'qtyKept+voidReturnsGoods' }],
  ['a quantity below zero is sold as one', stock('10', ['sold', '-2'], ['sale_voided', '-2']), after('9.00', '9.00'), after('10.00', '10.00'), { quantity_after_each_event: 'refusedMovement', quantity_on_hand: 'refusedMovement' }],
  ['a sale made before is voided', stock('10', ['sale_voided', '3']), after('10.00'), after('13.00'), { quantity_on_hand: 'voidReturnsGoods' }],
  ['a sale is made and voided', stock('10', ['sold', '3'], ['sold', '2'], ['sale_voided', '3']), after('7.00', '5.00', '5.00'), after('7.00', '5.00', '8.00')],
  ['an eighth of a kilo', stock('10.00', ['sold', '0.125'], ['sold', '0.125']), after('9.87', '9.74'), after('9.88', '9.75'), { quantity_on_hand: 'qtyKept' }],
  ['more sold than there is', stock('1', ['sold', '3']), after('-2.00'), after('-2.00')],
  ['a count and a delivery', stock('10', ['counted_and_set_to', '7'], ['stock_loaded', '20']), after('7.00', '27.00'), after('7.00', '27.00')],
  ['a delivery below zero', stock('10', ['stock_loaded', '-4']), after('6.00'), after('10.00'), { quantity_on_hand: 'refusedMovement' }],
]);

const convert = (from, to, a, b, quantity) => ({ from_on_hand: from, to_on_hand: to, pieces_per_from_unit: a, pieces_per_to_unit: b, quantity_converted: quantity });
const units = (from_on_hand_after, to_on_hand_after) => ({ from_on_hand_after, to_on_hand_after });
covers('pos_unit_conversion', 8, [
  ['units that do not come out even, a hair short', convert('9', '2.00', '3', '4', '3'), units('6.00', '5.99'), units('9.00', '2.00')],
  ['the same with more on hand', convert('9', '10.00', '3', '4', '3'), units('6.00', '14.00'), units('9.00', '10.00')],
  ['two boxes of twelve', convert('9', '2', '1', '12', '2'), units('7.00', '26.00'), units('7.00', '26.00')],
  ['the factors the other way round', convert('9', '2', '12', '1', '2'), units('7.00', '2.16'), units('9.00', '2.00'), { from_on_hand_after: 'wholePacks', to_on_hand_after: 'wholePacks+partRounding' }],
  ['one piece back to a box', convert('24', '0', '12', '1', '1'), units('23.00', '0.08'), units('24.00', '0.00'), { from_on_hand_after: 'wholePacks' }],
  ['two full boxes made', convert('30', '0', '12', '1', '24'), units('6.00', '2.00'), units('6.00', '2.00')],
  ['half a box', convert('3', '0', '1', '12', '0.5'), units('2.50', '6.00'), units('3.00', '0.00'), { to_on_hand_after: 'wholePacks' }],
  ['more than there is', convert('1', '0', '1', '12', '3'), units('-2.00', '36.00'), units('1.00', '0.00'), { from_on_hand_after: 'packOnHand' }],
]);

covers('pos_markup_price', 3, [
  ['a price that is not a whole centavo', { cost: '33.33', markup_percent: '15' }, { selling_price_on_screen: '38.33', selling_price_saved: '38.32' }, { selling_price_on_screen: '38.33', selling_price_saved: '38.33' }, { selling_price_saved: 'priceRounded' }],
  ['no cost yet', { cost: '0.00', markup_percent: '15' }, { selling_price_saved: '0.00' }, { selling_price_saved: null }, { selling_price_saved: 'costFirst' }],
  ['a whole price', { cost: '50.00', markup_percent: '20' }, { selling_price_on_screen: '60.00', selling_price_saved: '60.00' }, { selling_price_on_screen: '60.00', selling_price_saved: '60.00' }],
]);

// One trading day used by all the reports: A sells 1,170.00 for cash and 1,120.00 on account, B sells 560.00 for cash.
const TODAY = '2021-05-18';
const sold = (name, cashier, pay_type, total, vatable_sales, vat, non_vat, lines, more = {}) => ({
  sale: name, sold_at: `${TODAY} 11:30`, cashier, pay_type, voided: false, senior_box_ticked: false, total, vatable_sales, vat, non_vat, lines: lines.map(([item, price_charged, quantity = '1.00']) => ({ item, quantity, price_charged })), ...more,
});
const ITEMS = { fan: { cost: '800.00' }, lamp: { cost: '400.00' }, rice: { cost: '0.00' }, stove: { cost: '960.00' } };
const FIRST = sold('T1', 'A', 'cash', '1170.00', '1000.00', '120.00', '50.00', [['fan', '1120.00'], ['rice', '50.00']]);
const SECOND = sold('T2', 'A', 'credit', '1120.00', '1000.00', '120.00', '0.00', [['fan', '1120.00']]);
const THIRD = sold('T3', 'B', 'cash', '560.00', '500.00', '60.00', '0.00', [['lamp', '560.00']]);
const YESTERDAY = sold('T0', 'B', 'cash', '11200.00', '10000.00', '1200.00', '0.00', [['fan', '1120.00', '10.00']], { sold_at: '2021-05-17 16:00' });
const voided = (row) => ({ ...row, voided: true });
const day = (sales, more = {}) => ({ items: ITEMS, sales, report_date: TODAY, ...more });
const NOTHING = { report_shows: 'blank' };

const reading = (sales, cashier) => ({ items: ITEMS, sales, reading_date: TODAY, cashier });
covers('pos_x_reading', 5, [
  ['every sale before today was voided', reading([voided(YESTERDAY), sold('T5', 'A', 'cash', '224.00', '200.00', '24.00', '0.00', [['fan', '224.00']])], 'A'), { gross_sales: '224.00', tax: '24.00', net_sales: '200.00', previous_reading: 'blank', running_total: 'blank' }, { previous_reading: '0.00', running_total: '200.00' }, { running_total: 'firstDayCounts' }],
  ['the shared day', reading([YESTERDAY, FIRST, SECOND, THIRD], 'A'),
    { gross_sales: '2290.00', tax: '240.00', net_sales: '2050.00', non_vat: '50.00', transactions: '2', customers: '2', vat_line: '2290.00', previous_reading: '10000.00', running_total: '12550.00' },
    { gross_sales: '2290.00', tax: '240.00', net_sales: '2050.00', non_vat: '50.00', transactions: '2', customers: '2', vat_line: '240.00', previous_reading: '10000.00', running_total: '12550.00' },
    { vat_line: 'vatFigure' }],
  ['the first day', reading([FIRST], 'A'), { previous_reading: 'blank', running_total: 'blank' }, { previous_reading: '0.00', running_total: '1050.00' }, { previous_reading: 'zeroNotBlank', running_total: 'firstDayCounts' }],
  ['a voided sale of yesterday', reading([voided(YESTERDAY), FIRST], 'A'), { previous_reading: 'blank' }, { previous_reading: '0.00' }],
  ['a cashier who sold nothing', reading([FIRST], 'B'), NOTHING, NOTHING],
]);

const figures = (gross_sales, total_tax, net_sales, total_cost, gross_profit, cash_sales_line, total_charge, sales_count) => ({ gross_sales, total_tax, net_sales, total_cost, gross_profit, cash_sales_line, total_charge, sales_count });
const freeSale = (name, total, lines, more) => sold(name, 'A', 'cash', total, '0.00', '0.00', total, lines, more);
covers('pos_daily_sales_status_report', 6, [
  ['the shared day', day([FIRST, SECOND, THIRD]), { ...figures('2850.00', '305.36', '2544.64', '2000.00', '544.64', '2850.00', '1120.00', '3'), customers: '3' },
    { ...figures('2850.00', '300.00', '2550.00', '2000.00', '550.00', '1730.00', '1120.00', '3'), customers: '3' }, { total_tax: 'noTaxOnVatFree', cash_sales_line: 'cashIsCash' }],
  ['the first sale is voided', day([voided(FIRST), SECOND, THIRD]), { gross_sales: '1680.00' }, { gross_sales: '1680.00' }],
  ['no sale on account', day([THIRD]), { total_charge: 'blank' }, { total_charge: '0.00' }, { total_charge: 'zeroNotBlank' }],
  ['net sales are rounded before a quarter of a kilo is taken off', day([sold('T4', 'A', 'cash', '100.00', '89.29', '10.71', '0.00', [['cheese', '400.00', '0.25']])], { items: { cheese: { cost: '33.33' } } }),
    { total_tax: '10.71', net_sales: '89.29', total_cost: '8.33', gross_profit: '80.96' }, { net_sales: '89.29', total_cost: '8.33', gross_profit: '80.96' }],
  ['tax and net sales that both end in half a centavo', day([sold('T4', 'A', 'cash', '3.50', '3.13', '0.38', '0.00', [['soap', '3.50']])]), { total_tax: '0.38', net_sales: '3.13' }, { total_tax: '0.38', net_sales: '3.12' }, { net_sales: 'taxByLine' }],
  ['no sale at all', day([YESTERDAY]), NOTHING, NOTHING],
]);

covers('pos_cashier_sales_status_report', 3, [
  ['cashier B', day([FIRST, SECOND, THIRD], { cashier: 'B' }), figures('560.00', '60.00', '500.00', '400.00', '100.00', '560.00', '1120.00', '1'), figures('560.00', '60.00', '500.00', '400.00', '100.00', '560.00', '0.00', '1'), { total_charge: 'zeroNotBlank+ownCharges' }],
  ['cashier A', day([FIRST, SECOND, THIRD], { cashier: 'A' }), figures('2290.00', '245.36', '2044.64', '1600.00', '444.64', '2290.00', '1120.00', '2'), figures('2290.00', '240.00', '2050.00', '1600.00', '450.00', '1170.00', '1120.00', '2')],
  ['a cashier who sold nothing', day([FIRST], { cashier: 'B' }), NOTHING, NOTHING],
]);

const perCashier = [
  { cashier: 'A', transactions: '2', sales: '2290.00', tax: '240.00', net_sales: '2050.00' }, { cashier: 'B', transactions: '1', sales: '560.00', tax: '60.00', net_sales: '500.00' },
];
covers('pos_sales_per_cashier_report', 2, [
  ['the shared day', { items: ITEMS, sales: [YESTERDAY, FIRST, SECOND, THIRD], from_date: TODAY, to_date: TODAY }, ...Array(2).fill({ rows: perCashier })],
  ['both days in full', { items: ITEMS, sales: [YESTERDAY, voided(FIRST)], from_date: '2021-05-17', to_date: TODAY }, ...Array(2).fill({ rows: [{ cashier: 'B', transactions: '1', sales: '11200.00', tax: '1200.00', net_sales: '10000.00' }] })],
]);

const byType = [{ pay_type: 'cash', cashier: 'A', total: '1170.00' }, { pay_type: 'credit', cashier: 'A', total: '1120.00' }, { pay_type: 'cash', cashier: 'B', total: '560.00' }];
covers('pos_payment_type_report', 2, [
  ['the shared day', day([FIRST, SECOND, THIRD]), { rows: byType }, { rows: byType }],
  ['a card', day([{ ...THIRD, pay_type: 'credit_card' }, voided(FIRST)]), ...Array(2).fill({ rows: [{ pay_type: 'credit_card', cashier: 'B', total: '560.00' }] })],
]);

covers('pos_transaction_list_report', 2, [
  ['the shared day', day([FIRST, SECOND, THIRD]), { rows_shown: '3', total: '2850.00' }, { rows_shown: '3', total: '2850.00' }],
  ['a stored price that was cut', day([sold('T4', 'A', 'cash', '29.93', '26.72', '3.21', '0.00', [['fan', '9.97', '3.00']])]), { total: '29.93' }, { rows: [{ sale: 'T4', amount: '29.91' }], total: '29.91' }, { rows: 'amountFromLines', total: 'amountFromLines' }],
]);

covers('pos_product_sales_report', 5, [
  ['rows that round and a total that does not', day([sold('T5', 'A', 'cash', '13.64', '12.18', '1.46', '0.00', [['soap', '12.30', '0.55'], ['soap', '12.50', '0.55']])], { items: { soap: { cost: '10.00' } } }), { total_quantity: '1.10', total_sales: '13.64', overall_margin_ratio: '0.24' }, { total_sales: '13.65' }, { total_sales: 'amountFromLines' }],
  ['one item at two prices', day([sold('T7', 'A', 'cash', '180.00', '0.00', '0.00', '180.00', [['rice', '100.00'], ['rice', '80.00']])]), { total_sales: '180.00' },
    { rows: ['100.00', '80.00'].map((price) => ({ item: 'rice', price, quantity: '1.00', cost_total: '0.00', sales_total: price, profit: price, gross_profit_percent: '100.00' })) }],
  ['ten stoves', day([sold('T5', 'A', 'cash', '12000.00', '10714.29', '1285.71', '0.00', [['stove', '1200.00', '10.00']])]),
    { rows: [{ item: 'stove', price: '1200.00', quantity: '10.00', cost_total: '9600.00', sales_total: '12000.00', profit: '2400.00', gross_profit_percent: '25.00' }], total_quantity: '10.00', total_sales: '12000.00', overall_margin_ratio: '0.25' },
    { rows: [{ item: 'stove', price: '1200.00', quantity: '10.00', cost_total: '9600.00', sales_total: '12000.00', profit: '1114.29', gross_profit_percent: '10.40' }], total_sales: '12000.00', overall_margin_ratio: '0.10' },
    { rows: 'profitAfterVat', total_quantity: 'noMixedQuantity', overall_margin_ratio: 'marginOnSales+profitAfterVat' }],
  ['an item without a cost', day([sold('T6', 'A', 'cash', '50.00', '0.00', '0.00', '50.00', [['rice', '50.00']])]), { overall_margin_ratio: 'blank' }, { overall_margin_ratio: '1.00' }],
  ['a day without sales', day([]), { rows: [], total_sales: '0.00', overall_margin_ratio: 'blank' }, { rows: [], total_sales: '0.00', overall_margin_ratio: 'blank' }],
]);

const charge = (name, amount, more) => sold(name, 'A', 'credit', amount, amount, '0.00', '0.00', [['fan', amount]], more);
covers('pos_credit_charge_report', 2, [
  ['a voided sale', { sales: [charge('C1', '2500.00'), voided(charge('C2', '1000.00')), charge('C3', '800.00')] }, { rows_shown: '3' }, { rows_shown: '2' }, { rows: 'onlyWhatIsOwed', rows_shown: 'onlyWhatIsOwed' }],
  ['cash is left out', { sales: [FIRST, SECOND] }, ...Array(2).fill({ rows: [{ sale: 'T2', amount: '1120.00' }], rows_shown: '1' })],
]);

const buy = (...lines) => ({ lines: lines.map(([cost, quantity], index) => ({ item: `Item ${index}`, cost, quantity })) });
const papers = (screen_total, saved_quantities, printed_line_totals, printed_total) => ({ accepted: 'yes', screen_total, saved_quantities, printed_line_totals, printed_total });
const TWO_HALVES = buy(['10.50', '1.25'], ['10.50', '1.25']);
const HALVES = [papers('26.25', ['1.25', '1.25'], ['13.13', '13.13'], '26.25'), papers('26.26', ['1.25', '1.25'], ['13.13', '13.13'], '26.26'), { screen_total: 'linesAddUp', printed_total: 'linesAddUp' }];
const THIRDS = [papers('123.90', ['1.23'], ['123.00'], '123.00'), papers('123.90', ['1.24'], ['123.90'], '123.90'), { saved_quantities: 'qtyKept', printed_total: 'qtyKept' }];
const REFUSED = [{ accepted: 'no', printed_total: undefined }, { accepted: 'no', screen_total: null }];
const MINUS = [{ accepted: 'yes', printed_total: '-200.00' }, { accepted: 'no', printed_total: null }, { accepted: 'aboveZero', printed_total: 'aboveZero' }];

for (const calc of ['biz_purchase_order', 'biz_sales_order']) {
  covers(calc, 7, [
    ['a quantity that is saved as zero', buy(['500.00', '0.004'], ['41.50', '2.999']), papers('126.46', ['0.00', '2.99'], ['0.00', '124.09'], '124.09'), { screen_total: '126.46' }, { saved_quantities: 'qtyKept' }],
    ['four at 150.00', buy(['150.00', '4']), ...Array(2).fill(papers('600.00', ['4.00'], ['600.00'], '600.00'))],
    ['more digits than are kept', buy(['100.00', '1.239']), ...THIRDS],
    ['lines that end in half a centavo', TWO_HALVES, ...HALVES],
    ['a line of zero', buy(['100.00', '0'], ['50.00', '1']), ...REFUSED, { screen_total: 'aboveZero' }],
    ['a quantity below zero', buy(['100.00', '-2']), ...MINUS],
    ['no line at all', buy(), ...REFUSED, { screen_total: 'nothingToSave' }],
  ]);
}

covers('biz_receiving_report', 5, [
  ['ten at 110.00', buy(['110.00', '10']), ...Array(2).fill(papers('1100.00', ['10.00'], ['1100.00'], '1100.00'))],
  ['more digits than are kept', buy(['100.00', '1.239']), ...THIRDS],
  ['lines that end in half a centavo', TWO_HALVES, ...HALVES],
  ['a line of zero', buy(['100.00', '0'], ['50.00', '1']), papers('50.00', ['0.00', '1.00'], ['0.00', '50.00'], '50.00'), papers('50.00', ['1.00'], ['50.00'], '50.00'), { saved_quantities: 'zeroLineLeftOut' }],
  ['a quantity below zero', buy(['100.00', '-2']), ...MINUS],
]);

const move = (kind, quantity) => ({ kind, item: 'X', quantity });
const MOVED = [move('adjustment', '20'), move('purchase_order', '100'), move('received', '60'), move('sold', '25')];
const X = [{ item: 'X', cost: '185.50' }];
const changed = (current_shown, change, adjustment_value, on_hand) => ({ changes: [{ item: 'X', current_shown, change }], adjustment_value, inventory_list_after: [{ item: 'X', on_hand }] });
covers('biz_stock_adjustment', 5, [
  ['a count with three decimals ends above itself', { items: [{ item: 'X', cost: '42.25' }, { item: 'Y', cost: '20.00' }], movements: [move('adjustment', '10'), { kind: 'received', item: 'Y', quantity: '3' }], typed_quantity: { X: '5.129' } },
    { changes: [{ item: 'X', current_shown: '10.00', change: '-4.87' }, { item: 'Y', current_shown: '3.00', change: '-3.00' }], adjustment_value: '-265.76', inventory_list_after: [{ item: 'X', on_hand: '5.13' }, { item: 'Y', on_hand: '0.00' }] },
    { changes: [{ item: 'X', current_shown: '10.00', change: '-4.87' }], inventory_list_after: [{ item: 'X', on_hand: '5.13' }, { item: 'Y', on_hand: '3.00' }] }],
  ['a difference under a hundredth still makes a line', { items: X, movements: [move('adjustment', '20')], typed_quantity: { X: '20.004' } }, changed('20.00', '0.00', '0.00', '20.00'), { changes: [{ item: 'X', current_shown: '20.00', change: '0.00' }] }],
  ['counted 54', { items: X, movements: MOVED, typed_quantity: { X: '54' } }, changed('205.00', '-151.00', '-28010.50', '-96.00'), changed('55.00', '-1.00', '-185.50', '54.00'), { changes: 'onHandOnly', adjustment_value: 'onHandOnly', inventory_list_after: 'onHandOnly' }],
  ['not counted', { items: X, movements: MOVED, typed_quantity: {} }, changed('205.00', '-205.00', '-38027.50', '-150.00'), { changes: [], adjustment_value: '0.00', inventory_list_after: [{ item: 'X', on_hand: '55.00' }] }, { inventory_list_after: 'onlyCountedItems' }],
  ['only adjustments before', { items: X, movements: [move('adjustment', '20')], typed_quantity: { X: '18' } }, ...Array(2).fill(changed('20.00', '-2.00', '-371.00', '18.00'))],
]);

const listed = (on_hand, on_order, expected, value) => ({ rows: [{ item: 'X', on_hand, on_order, expected, value }] });
covers('biz_inventory_report', 5, [
  ['the shared example', { items: X, movements: MOVED }, listed('55.00', '40.00', '95.00', '17622.50'), listed('55.00', '40.00', '95.00', '10202.50'), { rows: 'valueOnHand' }],
  ['an order received in two parts', { items: X, movements: [move('purchase_order', '100'), move('received', '60'), move('received', '40')] }, ...Array(2).fill(listed('100.00', '0.00', '100.00', '18550.00'))],
  ['more received than ordered, then a new order', { items: X, movements: [move('purchase_order', '10'), move('received', '12'), move('purchase_order', '5')] }, listed('12.00', '3.00', '15.00', '2782.50'), listed('12.00', '5.00', '17.00', '2226.00')],
  ['two orders received at once', { items: X, movements: [move('purchase_order', '10'), move('purchase_order', '10'), move('received', '15')] }, listed('15.00', '5.00', '20.00', '3710.00'), listed('15.00', '5.00', '20.00', '2782.50')],
  ['an item that never moved', { items: X, movements: [] }, ...Array(2).fill(listed('0.00', '0.00', '0.00', '0.00'))],
]);

const trade = (kind, supplier, cost, quantity) => ({ kind, supplier, lines: [{ item: 'X', cost, quantity }] });
const balance = (purchase_cost, received_cost, left) => ({ rows: [{ supplier: 'North', purchase_cost, received_cost, balance: left }] });
covers('biz_supplier_balance_report', 3, [
  ['the cost rose before the delivery', { transactions: [trade('purchase_order', 'North', '100.00', '10'), trade('received', 'North', '110.00', '10')] }, balance('1000.00', '1100.00', '-100.00'), balance(null, '1100.00', '1100.00'), { rows: 'owedNotOrdered' }],
  ['more received than ordered', { transactions: [trade('purchase_order', 'North', '100.00', '10'), trade('received', 'North', '100.00', '12')] }, balance('1000.00', '1200.00', '-200.00'), balance(null, '1200.00', '1200.00')],
  ['nothing received yet', { transactions: [trade('purchase_order', 'North', '100.00', '10')] }, balance('1000.00', '0.00', '1000.00'), balance(null, '0.00', '0.00')],
]);

const typed = (...lines) => ({ lines: lines.map(([unit_price, quantity_typed]) => ({ unit_price, quantity_typed })) });
covers('suite_purchase_order', 8, [
  ['a comma and a word', typed(['40.10', '1.255'], ['2.50', '1,200'], ['99.00', 'ten']), { quantities_used: ['1.255', '1200.00', '1.00'], total_amount: '3149.33' }, { total_amount: null }, { total_amount: 'numberOnly' }],
  ['a minus sign behind the number', typed(['100.00', '5-']), { quantities_used: ['-5.00'], total_amount: '-500.00' }, { quantities_used: null }, { quantities_used: 'aboveZero' }],
  ['a quantity with three decimals', typed(['100.00', '1.239']), ...Array(2).fill({ quantities_used: ['1.239'], total_amount: '123.90' })],
  ['the worked example', typed(['125.75', '10'], ['33.33', '2.5']), ...Array(2).fill({ quantities_used: ['10.00', '2.50'], total_amount: '1340.83' })],
  ['the first quantity is changed', typed(['125.75', '20'], ['33.33', '2.5']), ...Array(2).fill({ total_amount: '2598.33' })],
  ['a letter for a zero', typed(['100.00', '12o']), { quantities_used: ['1.00'], total_amount: '100.00' }, { quantities_used: null, total_amount: null }, { quantities_used: 'numberOnly' }],
  ['a blank', typed(['100.00', '']), { quantities_used: ['1.00'] }, { quantities_used: null }],
  ['zero', typed(['100.00', '0']), { quantities_used: ['0.00'], total_amount: '0.00' }, { quantities_used: null }, { total_amount: 'aboveZero' }],
]);

const REASONS_WRITTEN = 58;

// Each case has something in it that could be taken for the cause and is not: [what it shows, calculation, input, the reasons of the fields named].
const FINE = '0.33333';
const PLAIN = { senior_discountable: false };
const TWICE_NINE = [['rice', '9.99', '0.50'], ['rice', '9.99', '0.50']];
const counted = (movements, count) => ({ items: X, movements, typed_quantity: { X: count } });
const north = (kind, ...lines) => ({ kind, supplier: 'North', lines: lines.map(([cost, quantity]) => ({ item: 'X', cost, quantity })) });
const fives = () => sold('T4', 'A', 'cash', '15.00', '13.39', '1.62', '0.00', Array(3).fill(['soap', '5.00']));
const seniorCut = (total) => sold('T7', 'A', 'cash', total, '26.72', '3.21', '0.00', [['soap', '9.97', '3.00']], { senior_box_ticked: true });
const WHY = [
  ['a senior buys goods without VAT, and only the half centavo differs', 'pos_line', line(goods('100.05', '0.5', NO_VAT), true), { line_total: undefined }],
  ['the item is not one for the discount', 'pos_line', line(goods('7.70', '3', PLAIN), true), { line_vat: 'exactHalf', unit_price: undefined }],
  ['a weighed amount is rounded before the VAT is taken', 'pos_line', line(goods('10.30', '0.33', PLAIN)), { line_vat: undefined }],
  ['a weighed amount that rounds up, so its VAT does too', 'pos_line', line(goods('15.93', '0.29', PLAIN)), { line_vat: 'vatFromCharged', line_total: undefined }],
  ['five decimals', 'pos_line', line(goods('9.00', FINE)), { line_total: 'fourDecimals' }],
  ['a price above 1,000 on the slip', 'pos_sale', sale([goods('1120.50')], '2000.00'), { receipt_unit_prices: 'slipPriceInFull', receipt_line_amounts: 'slipAmountInFull', sales_list_amount: undefined }],
  ['centavos above 100 on the slip', 'pos_sale', sale([goods('128.55')], '200.00'), { receipt_unit_prices: 'slipPriceInFull', receipt_line_amounts: 'slipAmountInFull' }],
  ['a price that fits, with an amount that does not', 'pos_sale', sale([goods('64.25', '3')], '200.00'), { receipt_unit_prices: undefined, receipt_line_amounts: 'slipAmountInFull' }],
  ['a senior ticket where the slip is short and the price is another', 'pos_sale', sale([goods('1120.50', '1', NO_VAT)], '2000.00', true), { total_due: undefined, receipt_unit_prices: 'slipShowsDiscount+slipPriceInFull', receipt_line_amounts: undefined }],
  ['an eighth of a kilo at a price the slip cuts', 'pos_sale', sale([goods('1000.00', '0.125')], '200.00'), { item_count: 'qtyKept', sales_list_amount: 'qtyKept', receipt_line_amounts: 'qtyKept' }],
  ['a senior scanned late, with VAT in the goods', 'pos_sale', sale([goods('112.00', '1', { scanned_after_senior_box: true })], '200.00', true), { total_due: 'seniorVatOut+seniorAllGoods', vat: 'seniorExempt+seniorAllGoods' }],
  ['a late item that is not one for the discount', 'pos_sale', sale([goods('112.00', '1', { ...PLAIN, scanned_after_senior_box: true }), goods('56.00')], '200.00', true), { total_due: 'seniorVatOut', vat: 'seniorExempt' }],
  ['weighed goods without a price that was cut', 'pos_sale', sale([goods('9.99', '0.5', PLAIN), goods('9.99', '0.5', PLAIN)], '20.00'), { sales_list_amount: 'grossRounded', receipt_line_amounts: undefined }],
  ['a paid sale is voided and one sale is not whole', 'pos_credit_limit', { credit_limit: '500.00', credit_sales_oldest_first: [credit('100.00', true, true), credit('50.25')] }, { credit_left: 'exactCredit' }],
  ['a voided sale that is not whole', 'pos_credit_limit', { credit_limit: '500.25', credit_sales_oldest_first: [credit('100.00', false, true), credit('50.50')] }, { credit_left: 'exactCredit+voidFreesCredit' }],
  ['a sale is voided before a count, and then an eighth is sold', 'pos_stock_balance', stock('10', ['sold', '3'], ['sale_voided', '3'], ['counted_and_set_to', '5'], ['sold', '0.125']), { quantity_after_each_event: 'qtyKept+voidReturnsGoods', quantity_on_hand: 'qtyKept' }],
  ['five decimals are sold', 'pos_stock_balance', stock('10', ['sold', FINE]), { quantity_on_hand: 'fourDecimals+partRounding' }],
  ['more than there is and not whole', 'pos_unit_conversion', convert('1', '0', '1', '12', '3'), { from_on_hand_after: 'packOnHand' }],
  ['a third of a kilo in whole packs', 'pos_unit_conversion', convert('1.125', '0', '1', '12', '1'), { from_on_hand_after: 'qtyKept', to_on_hand_after: undefined }],
  ['units that do not fit into each other', 'pos_unit_conversion', convert('5', '1', '7', '12', '1'), { from_on_hand_after: 'evenPack' }],
  ['a mark-up below zero', 'pos_markup_price', { cost: '50.00', markup_percent: '-5' }, { selling_price_saved: 'markupAboveZero' }],
  ['a stored VAT that is a centavo off', 'pos_x_reading', reading([YESTERDAY, sold('T8', 'A', 'cash', '1120.00', '1000.00', '120.01', '0.00', [['fan', '1120.00']])], 'A'), { gross_sales: undefined, tax: 'vatPerLine', net_sales: 'vatPerLine', vat_line: 'vatPerLine+vatFigure' }],
  ['a stored total that is a centavo off', 'pos_x_reading', reading([YESTERDAY, sold('T8', 'A', 'cash', '1120.01', '1000.01', '120.00', '0.00', [['fan', '1120.00']])], 'A'), { gross_sales: 'amountFromLines', tax: undefined, net_sales: 'amountFromLines' }],
  ['a line that was taken back', 'pos_payment_type_report', day([sold('T9', 'A', 'cash', '560.00', '500.00', '60.00', '0.00', [['fan', '1120.00'], ['lamp', '560.00', '-1.00']])]), { rows: 'aboveZero' }],
  ['everything is vatable and paid in cash', 'pos_daily_sales_status_report', day([THIRD]), { total_tax: undefined, gross_profit: undefined, cash_sales_line: undefined }],
  ['a cost of three decimals', 'pos_daily_sales_status_report', day([THIRD], { items: { lamp: { cost: '400.125' } } }), { total_cost: 'costKept', gross_profit: 'costKept+costPerLine' }],
  ['an eighth of a kilo at whole cost', 'pos_daily_sales_status_report', day([freeSale('T1', '12.50', [['rice', '100.00', '0.125']])], { items: { rice: { cost: '80.00' } } }), { total_cost: 'qtyKept' }],
  ['two halves at an odd cost', 'pos_daily_sales_status_report', day([freeSale('T1', '10.00', [['rice', '10.00', '0.50'], ['rice', '10.00', '0.50']])], { items: { rice: { cost: '9.99' } } }), { total_cost: 'costPerLine', total_tax: 'noTaxOnVatFree', gross_profit: 'costPerLine+noTaxOnVatFree' }],
  ['only cash was taken, and a stored total is a centavo off', 'pos_daily_sales_status_report', day([{ ...THIRD, total: '560.01' }]), { cash_sales_line: 'amountFromLines' }],
  ['the whole profit is VAT', 'pos_product_sales_report', day([THIRD], { items: { lamp: { cost: '500.00' } } }), { overall_margin_ratio: 'profitAfterVat' }],
  ['a cashier with sales on account beside those of another', 'pos_cashier_sales_status_report', day([SECOND, { ...THIRD, pay_type: 'credit' }], { cashier: 'B' }), { total_charge: 'ownCharges' }],
  ['no profit is lost to VAT', 'pos_product_sales_report', day([freeSale('T5', '9.99', TWICE_NINE)], { items: { rice: { cost: '8.00' } } }), { total_sales: 'amountFromLines', overall_margin_ratio: 'marginOnSales' }],
  ['a voided sale beside one that is off', 'pos_credit_charge_report', { sales: [voided(FIRST), { ...SECOND, total: '1120.01' }] }, { rows: 'amountFromLines', rows_shown: undefined }],
  ['a voided sale on account beside one that is off', 'pos_credit_charge_report', { sales: [voided(SECOND), { ...SECOND, sale: 'T9', total: '1120.01' }] }, { rows: 'amountFromLines+onlyWhatIsOwed', rows_shown: 'onlyWhatIsOwed' }],
  ['three decimals in a paper where only the adding differs', 'biz_purchase_order', TWO_HALVES, { printed_total: 'linesAddUp', saved_quantities: undefined }],
  ['both the adding and the quantity', 'biz_purchase_order', buy(['10.50', '1.25'], ['10.50', '1.25'], ['1.00', '1.129']), { screen_total: 'linesAddUp', saved_quantities: 'qtyKept', printed_total: 'qtyKept+linesAddUp' }],
  ['a line of zero that is left out of a paper that also cuts', 'biz_receiving_report', buy(['100.00', '0'], ['100.00', '1.239']), { saved_quantities: 'qtyKept+zeroLineLeftOut', printed_total: 'qtyKept' }],
  ['a count is missing and nothing was ordered or sold', 'biz_stock_adjustment', { items: X, movements: [move('adjustment', '20')], typed_quantity: {} }, { changes: 'onlyCountedItems', adjustment_value: 'onlyCountedItems', inventory_list_after: 'onlyCountedItems' }],
  ['an eighth of a kilo is counted', 'biz_stock_adjustment', counted([move('adjustment', '20')], '18.125'), { changes: 'qtyKept', inventory_list_after: undefined }],
  ['an order below zero, and a sale', 'biz_stock_adjustment', counted([move('adjustment', '20'), move('received', '-4')], '18'), { changes: 'refusedMovement', inventory_list_after: undefined }],
  ['a value that rounds in two steps', 'biz_inventory_report', { items: [{ item: 'X', cost: '0.99' }], movements: [move('adjustment', '0.5'), move('adjustment', '0.5')] }, { rows: 'valueKept' }],
  ['more came than was ordered, and nothing is left on order', 'biz_inventory_report', { items: X, movements: [move('purchase_order', '10'), move('received', '12'), move('purchase_order', '2')] }, { rows: 'valueOnHand+ordersMatched' }],
  ['a supplier whose lines round', 'biz_supplier_balance_report', { transactions: [north('received', ['10.50', '1.25'], ['10.50', '1.25'])] }, { rows: 'linesAddUp+owedNotOrdered' }],
  ['a supplier order that is not taken', 'biz_supplier_balance_report', { transactions: [north('received', ['100.00', '1']), north('received', ['100.00', '-1'])] }, { rows: 'aboveZero+owedNotOrdered' }],
  ['three lines of 5.00, all with VAT', 'pos_daily_sales_status_report', day([fives()]), { gross_sales: undefined, total_tax: 'taxByLine', net_sales: 'taxByLine' }],
  ['three lines of 5.00 beside goods without VAT', 'pos_daily_sales_status_report', day([fives(), freeSale('T5', '50.00', [['rice', '50.00']])]), { total_tax: 'noTaxOnVatFree+taxByLine', net_sales: 'noTaxOnVatFree+taxByLine' }],
  ['a senior price saved without its last decimals', 'pos_daily_sales_status_report', day([seniorCut('29.93')]), { gross_sales: 'savedPriceCut', cash_sales_line: 'savedPriceCut' }],
  ['a senior sale that is off by more than was cut', 'pos_daily_sales_status_report', day([seniorCut('30.93')]), { gross_sales: 'amountFromLines' }],
  ['a sale saved without a line', 'pos_daily_sales_status_report', day([THIRD, sold('T5', 'A', 'cash', '100.00', '89.29', '10.71', '0.00', [])]), { gross_sales: 'nothingToSave', sales_count: 'nothingToSave' }],
  ['a sale above ten million beside one that is not', 'pos_daily_sales_status_report', day([THIRD, sold('T5', 'A', 'cash', '11200000.00', '10000000.00', '1200000.00', '0.00', [['truck', '11200000.00']])]), { gross_sales: 'tenMillion', total_tax: 'tenMillion', sales_count: 'tenMillion' }],
  ['goods given away beside goods with VAT and beside goods without', 'pos_product_sales_report', day([freeSale('T5', '50.00', [['rice', '50.00'], ['soap', '0.00']]), sold('T6', 'A', 'cash', '560.00', '500.00', '60.00', '0.00', [['lamp', '560.00'], ['soap', '0.00']])]), { rows: 'profitAfterVat' }],
  ['goods given away', 'pos_payment_type_report', day([freeSale('T5', '0.00', [['rice', '0.00']])]), { rows: 'nothingPaid' }],
  ['an item without VAT in one sale and with VAT in another', 'pos_x_reading', reading([YESTERDAY, FIRST, sold('T6', 'A', 'cash', '50.00', '44.64', '5.36', '0.00', [['rice', '50.00']])], 'A'), { tax: undefined, non_vat: undefined }],
  ['a sale of five decimals is voided, and then one and a half', 'pos_stock_balance', stock('10', ['sale_voided', FINE], ['sold', '2'], ['sale_voided', '1.5']), { quantity_on_hand: 'voidReturnsGoods', quantity_after_each_event: 'voidReturnsGoods' }],
  ['five decimals are sold beside an eighth', 'pos_stock_balance', stock('10', ['sold', FINE], ['sold', '0.125']), { quantity_on_hand: 'qtyKept+fourDecimals' }],
  ['a price of three decimals', 'pos_line', line(goods('12.345', '2')), { unit_price: undefined, line_total: 'priceAsTyped' }],
  ['a price of three decimals on the slip', 'pos_sale', sale([goods('12.345', '2')], '30.00'), { total_due: 'priceAsTyped', receipt_line_amounts: 'priceAsTyped' }],
  ['cash of a tenth of a centavo', 'pos_sale', sale([goods('12.34')], '20.001'), { accepted: 'wholeCentavos', change: 'wholeCentavos' }],
  ['a delivery that cost nothing', 'biz_receiving_report', buy(['0.00', '1000']), { accepted: undefined, saved_quantities: undefined, printed_total: undefined }],
  ['a senior price that is cut on the slip', 'pos_sale', sale([goods('12.47')], '20.00', true), { receipt_unit_prices: 'slipShowsDiscount+partRounding', change: 'seniorVatOut' }],
  ['VAT of a day that is rounded on each line', 'pos_x_reading', reading([fives()], 'A'), { tax: undefined, vat_line: 'vatFigure+partRounding' }],
  ['VAT of a day that comes out even', 'pos_x_reading', reading([THIRD], 'B'), { vat_line: 'vatFigure' }],
  ['a typed total that rounds by line', 'suite_purchase_order', typed(['10.50', '1.25'], ['10.50', '1.25']), { quantities_used: undefined, total_amount: 'linesAddUp' }],
];

test('A reason is given only for what causes the difference, and two when it takes two', async () => {
  assert.equal(WHY.length, 63);
  for (const [what, calc, input, wanted] of WHY) assert.deepEqual(only((await SHOP[calc](input)).reasons, wanted), wanted, what);
});

// These say that a field means something else in the suite, so wherever the field differs they are part of the cause.
const ANOTHER_MEANING = ['vatFigure', 'noMixedQuantity', 'owedNotOrdered'];

test('Every reason is given in some case, and left out in another where it could be the cause and is not', async () => {
  const [given, leftOut] = [new Set(), new Set()];
  for (const [calc, input] of [...EXAMPLES, ...WHY.map(([, name, asked]) => [name, asked])]) {
    for (const [field, reason] of Object.entries((await SHOP[calc](input)).reasons)) {
      for (const id of reason.split('+')) given.add(id);
      for (const id of CAUSES[calc][field] ?? CAUSES[calc].all ?? []) if (!reason.split('+').includes(id)) leftOut.add(id);
    }
  }
  const listed = new Set(Object.values(CAUSES).flatMap((fields) => Object.values(fields).flat()));
  assert.ok(listed.size > 30);
  assert.deepEqual(Object.keys(REASON_TEXTS).filter((id) => !given.has(id)), ['causeNotFound']);
  assert.deepEqual([...listed].filter((id) => !leftOut.has(id)), ANOTHER_MEANING);
});

/** These reasons are about rounding only, so they can make no more than a centavo for each line. */
const ROUNDING = ['exactHalf', 'grossRounded', 'vatFromCharged', 'vatSplitAddsUp', 'linesAddUp', 'taxByLine', 'vatPerLine', 'costPerLine', 'priceRounded'];
/** A paper that is refused has no figures, so there is no difference to add up. */
const REFUSALS = ['aboveZero', 'fourDecimals', 'nothingToSave', 'numberOnly'];
const linesOf = (value) => (Array.isArray(value) ? value.reduce((count, each) => count + linesOf(each), value.length) : value && typeof value === 'object' ? linesOf(Object.values(value)) : 0);
/** The amounts in a field, one after another. A percent is not an amount. */
const amountsOf = (value, name) => (name === 'gross_profit_percent' ? [] : value && typeof value === 'object' ? Object.entries(value).flatMap(([key, each]) => amountsOf(each, key)) : [value]);
/** Every figure in a field, percents too. */
const figuresOf = (value) => (value && typeof value === 'object' ? Object.values(value).flatMap(figuresOf) : [value]);
const sorted = (value) => (typeof value?.[0] === 'object' ? [...value].sort((a, b) => (JSON.stringify(a) < JSON.stringify(b) ? -1 : 1)) : value);

/**
 * What rounding makes of the first amount it changes, or null. The two workings are done again with nothing rounded and nothing cut off. A blank counts as nothing. Rows that are
 * only on one side cannot be set beside each other, so then it gives undefined.
 */
function shareOfRounding(without, named) {
  const amount = (value) => (/^-?\d+(\.\d+)?$/.test(value) ? value : 0);
  const [earlier, suite, exactEarlier, exactSuite] = [without([]), without(named), exactly(() => without([])), exactly(() => without(named))].map((value) => figuresOf(sorted(value)).map(amount));
  if (earlier.length !== suite.length) return undefined;
  for (const [at, value] of earlier.entries()) {
    if (value === suite[at]) continue;
    const [difference, exact] = [dec(value).sub(suite[at]), dec(exactEarlier[at]).sub(exactSuite[at])];
    if (!difference.eq(exact.round(2))) return difference.sub(exact).toString();
  }
  return null;
}

/** What is wrong with the reasons given: a remainder they leave, one that makes no difference, or one about rounding that makes too much. */
function unaccounted(calc, input, { earlier, suite, reasons }) {
  const wrong = [];
  for (const [field, reason] of Object.entries(reasons)) {
    if (!(field in earlier) || suite[field] === null || (suite.accepted === 'no' && REFUSALS.includes(reason))) continue;
    const named = reason.split('+');
    const without = (causes) => EARLIER[calc](input, new Set(causes))[field];
    const whole = without(named);
    const rounding = shareOfRounding((causes) => without(causes), named);
    const saysSo = /\b(round(s|ed|ing)?|cut)\b/.test(named.map((id) => REASON_TEXTS[id].text).join(' '));
    if (rounding && !saysSo) wrong.push(`${calc} ${field}: ${reason} does not say that ${rounding} is rounding`);
    if (rounding === null && named.includes('partRounding')) wrong.push(`${calc} ${field}: nothing in the difference is rounding`);
    try {
      assert.deepEqual(sorted(whole), sorted(suite[field]));
    } catch {
      wrong.push(`${calc} ${field}: ${reason} leaves ${JSON.stringify(whole)} against ${JSON.stringify(suite[field])}`);
    }
    for (const cause of named.filter((each) => each !== 'partRounding')) {
      const kept = without(named.filter((each) => each !== cause));
      const [more, less] = [kept, whole].map((value) => amountsOf(value));
      const gaps = more.map((value, at) => (value === less[at] || !/^-?[0-9.]+$/.test(value) || !/^-?[0-9.]+$/.test(less[at]) ? dec(0) : dec(value).sub(less[at]).abs()));
      if (JSON.stringify(kept) === JSON.stringify(whole)) wrong.push(`${calc} ${field}: ${cause} makes no difference`);
      if (ROUNDING.includes(cause) && gaps.some((gap) => gap.cmp(dec(linesOf(input)).div(100)) > 0)) wrong.push(`${calc} ${field}: ${cause} is about rounding and makes ${gaps.join(', ')}`);
    }
  }
  return wrong;
}

test('What the reasons of a field make together is the whole difference, and a rounding reason makes no more than a centavo a line', async () => {
  const cases = [...EXAMPLES, ...WHY.map(([, calc, input]) => [calc, input])];
  assert.ok(cases.length > 120);
  let checked = 0;
  for (const [calc, input] of cases) {
    const answer = await SHOP[calc](input);
    assert.deepEqual(unaccounted(calc, input, answer), []);
    checked += Object.keys(answer.reasons).length;
  }
  assert.ok(checked > 200);
});

test('A reason that is left out, or that does not belong there, leaves a remainder that is found', async () => {
  const input = day([fives(), freeSale('T5', '50.00', [['rice', '50.00']])]);
  const { earlier, suite } = await SHOP.pos_daily_sales_status_report(input);
  const found = (reason) => unaccounted('pos_daily_sales_status_report', input, { earlier, suite, reasons: { total_tax: reason } });
  assert.deepEqual(found('noTaxOnVatFree+taxByLine'), []);
  for (const short of ['taxByLine', 'noTaxOnVatFree']) assert.equal(found(short).filter((fault) => fault.includes(`${short} leaves`)).length, 1);
  assert.deepEqual(found('noTaxOnVatFree+taxByLine+cashIsCash'), ['pos_daily_sales_status_report total_tax: cashIsCash makes no difference']);
});

test('A reason that does not say in words that a centavo is rounding is found', async () => {
  const input = reading([fives()], 'A');
  const { earlier, suite } = await SHOP.pos_x_reading(input);
  assert.deepEqual(unaccounted('pos_x_reading', input, { earlier, suite, reasons: { vat_line: 'vatFigure+partRounding' } }), []);
  assert.deepEqual(unaccounted('pos_x_reading', input, { earlier, suite, reasons: { vat_line: 'vatFigure' } }), ['pos_x_reading vat_line: vatFigure does not say that -0.012857142857142857142857143 is rounding']);
});

test('A difference no fault explains is said to be unexplained, and is never given a likely reason', () => {
  assert.equal(causeOf(['qtyKept', 'linesAddUp'], () => ({ total: '1.00' }), (figures) => figures.total === '2.00'), 'causeNotFound');
  assert.equal(SHOP_REASONS.causeNotFound.right, 'ask');
});

test('Every reason is told in plain sentences with a side to trust, two together say both, and every calculation of the shop is there', () => {
  assert.equal(Object.keys(SHOP).length, 21);
  assert.equal(Object.keys(REASON_TEXTS).length, REASONS_WRITTEN);
  assert.ok(Object.keys(SHOP_REASONS).length > REASONS_WRITTEN);
  for (const [id, { text, right }] of Object.entries(SHOP_REASONS)) {
    assert.match(text, /^[A-Z][ -~]+\.$/);
    assert.ok(['suite', 'earlier', 'ask'].includes(right));
    for (const part of id.split('+')) assert.ok(text.includes(REASON_TEXTS[part].text), id);
  }
});
