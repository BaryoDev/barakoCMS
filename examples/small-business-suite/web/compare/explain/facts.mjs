// What the facts of each calculation look like, so a fact that is missing or cannot be right is found and named when the suite takes none of it.
import { dec } from '../../engine/decimal.mjs';
import { isDay } from '../../shell/dates.mjs';

const isBlank = (value) => value === null || value === undefined || value === '';
const DAY = '2021-05-18';

function numberOf(value) {
  try {
    return isBlank(value) ? null : dec(value);
  } catch (error) {
    if (error.name !== 'DecimalError') throw error;
    return error.code === 'overflow' ? 'overflow' : null;
  }
}

/** Below zero, too large and too fine are only suspected: another part of the suite may take such a figure. */
const figure = ({ most = 10_000_000, decimals = 2, sample = '1' } = {}) => ({
  sample,
  wrong(value) {
    const number = numberOf(value);
    if (number === null) return 'factNotANumber';
    if (number === 'overflow' || number.cmp(most) > 0) return 'factTooLarge';
    if (number.cmp(0) < 0) return 'factBelowZero';
    if (!number.eq(number.round(decimals))) return decimals === 0 ? 'factNotWhole' : 'factTooFine';
    return null;
  },
});
const oneOf = (...words) => ({ sample: words[0], wrong: (value) => (words.includes(value) ? null : 'factOtherWord') });

const money = figure();
const cost = figure({ decimals: 4 });
const quantity = figure({ most: 1_000_000, decimals: 4 });
const count = figure({ most: 1_000_000, decimals: 0 });
const percent = figure({ most: 100, sample: '10' });
const rate = figure({ most: 1, decimals: 4, sample: '0.12' });
const number = { ...count, sample: 1 };
const name = { sample: 'Sample', wrong: (value) => (typeof value === 'string' && value !== '' ? null : 'factNoName') };
const note = { sample: '', wrong: (value) => (typeof value === 'string' ? null : 'factNoName') };
const yesNo = oneOf(false, true);
const day = { sample: DAY, wrong: (value) => (typeof value === 'string' && isDay(value) ? null : 'factNoDate') };
const time = { sample: `${DAY} 13:20`, wrong: (value) => (typeof value === 'string' && isDay(value.slice(0, 10)) && /^.{10} ([01]\d|2[0-3]):[0-5]\d$/.test(value) ? null : 'factNoDate') };
/** Anything typed there has a meaning of its own, but nobody can work with a number of 40 digits. */
const typed = { sample: '1', wrong: (value) => (numberOf(value) === 'overflow' ? 'factTooLarge' : null) };

const EACH = Symbol('each');
/** Entries by a name that is itself a fact, such as the cost of each item. */
const byName = (key, shape) => ({ [EACH]: shape, key });

const payType = oneOf('cash', 'credit_card', 'check', 'charge_to_account', 'from_deposit');
const discount = { kind: oneOf('percent', 'none', 'amount', 'percent_then_amount'), percent, amount: money };
const extras = { extra_beds: count, extra_bed_price: money, extra_breakfasts: count, extra_breakfast_price: money };
const bill = {
  charges: { rooms: [money], amenities: [money], other_charges: [money], function_rooms: [money], packages: [money], restaurant: [money] },
  payments: [money], senior_or_pwd_ids: count, guests: count, whole_bill_discount: discount, vat_rate: rate, senior_pwd_rate: rate,
};
const pack = { price: money, extra_guests: count, price_per_extra_guest: money };
const counts = byName('100', count);
const shift = { id: number, date: day, opening_counts: counts, closing_counts: counts, card_slips_amount: money, number_of_checks: count, checks_amount: money, overage: money, deficit: money };
const stays = {
  bookings: [{
    booking: name, guest: name,
    room_nights: [{ line: name, room: name, date: day, original_rate: money, rate_charged: money, extras: money, senior_or_pwd: yesNo, general_discount: yesNo, amount_paid_so_far: money }],
    amenities: [{ line: name, item: name, price_after_discount: money, quantity: count, total: money }], function_rooms: [{ line: name, room: name, date: day, total: money }],
    packages: [{ line: name, total: money }], other_charges: [{ line: name, total: money }],
  }],
  payments: [{ booking: name, for_line: name, pay_type: payType, amount: money, paid_at: time, shift: number }],
};
const inShift = [{ shift: number, amount: money }];
const severalShifts = { from_shift: number, to_shift: number, shifts: [shift], ...stays, deposits: inShift, refunds: inShift, account_collections: inShift };
const period = {
  from_date: day, to_date: day,
  bookings: [{
    booking: name, status: oneOf('settled', 'open', 'checked_out_not_settled'), checked_out: time, room_nights: [{ room: name, night_total: money }], number_of_room_nights: count, number_of_payments: count,
    total_paid: money, vat: money, senior_pwd_discount: money, discount: money,
  }],
};
const goods = { item: name, price: money, quantity, vatable: yesNo, senior_discountable: yesNo };
const ticket = { senior_box_ticked: yesNo, vat_rate: rate, senior_pwd_rate: rate };
const sales = [{
  sale: name, sold_at: time, cashier: name, pay_type: oneOf('cash', 'credit_card', 'credit'), voided: yesNo, senior_box_ticked: yesNo, total: money, vatable_sales: money, vat: money, non_vat: money,
  lines: [{ item: name, quantity, price_charged: money }],
}];
const sold = { items: byName('Sample', { cost }), sales };
const paper = { lines: [{ item: name, cost, quantity }] };
const moved = { items: [{ item: name, cost }], movements: [{ kind: oneOf('adjustment', 'purchase_order', 'received', 'sold'), item: name, quantity }] };

/** By calculation: an object by its fields, a list by what one entry of it looks like. */
export const FACTS = {
  hotel_room_nights: { nights: [{ rate_charged: money, ...extras }] },
  hotel_room_senior_rate: { nights: [{ rate: money, senior_or_pwd: yesNo, general_discount_already: yesNo, ...extras }] },
  hotel_room_general_discount: { rate: money, discount, senior_discount_already: yesNo, ...extras },
  hotel_amenity_discount: { unit_price: money, quantity: count, discounts_in_order: [discount] },
  hotel_bill_screen: { ...bill, booking_already_saved: yesNo },
  hotel_bill_saved: bill,
  hotel_agent_share: { total_charges: money, agent_percent: percent, agent_amount: money },
  hotel_package_total: { packages: [pack] },
  hotel_other_charges: { charges: [{ quantity: count, price: money }] },
  hotel_payment_spread: {
    amount_paid: money, pay_type: payType, lines: [{ kind: oneOf('room_night', 'amenity', 'other_charge', 'function_room', 'package'), total: money, already_paid: money }], deposits: [money],
    earlier_payments_from_deposit: [money],
  },
  hotel_deposit_balance: { events: [{ what: oneOf('deposit', 'payment_from_deposit', 'refund_a_payment', 'return_deposit'), amount: money }] },
  hotel_open_balance: bill,
  hotel_guest_receivable: { payments: [{ pay_type: payType, amount: money }], collections: [money] },
  hotel_registration_card: { nights: [{ room: name, date: day, rate_charged: money, extra_bed_amount: money }] },
  hotel_shift_close: {
    opening_counts: counts, payments: [{ pay_type: payType, amount: money }], deposits: [money], refunds: [money], account_collections: [money], closing_counts: counts, card_slips_amount: money, number_of_checks: count,
    checks_amount: money,
  },
  hotel_daily_cash_report: { shift, report_printed_on: day, ...stays, deposits: [money], refunds: [money], account_collections: [money] },
  hotel_cash_summary_report: severalShifts,
  hotel_accounting_entries_report: severalShifts,
  hotel_room_revenue_report: period,
  hotel_sales_by_transaction_report: period,
  hotel_statement_of_account: {
    bookings: [{ booking: name, status: oneOf('settled', 'open'), checked_out: time, payments: [{ pay_type: payType, amount: money, reference_code: note, reference_number: note }] }],
    collections: [{ posted_at: time, amount: money, explanation: note, bank: note, check_number: note }],
  },
  hotel_event_contract: {
    packages: [pack], function_rooms: [{ total: money }], other_charges: [{ quantity: count, price: money }],
    payments: [{ for: oneOf('package', 'function_room', 'other_charge', 'room_night', 'amenity'), amount: money, reference_number: note }],
  },
  pos_line: { line: goods, ...ticket },
  pos_sale: { lines: [goods], ...ticket, tendered: money },
  pos_credit_limit: { credit_limit: money, credit_sales_oldest_first: [{ total: money, paid: yesNo, voided: yesNo }] },
  pos_stock_balance: { opening_quantity: quantity, events: [{ what: oneOf('stock_loaded', 'sold', 'counted_and_set_to', 'sale_voided'), quantity }] },
  pos_unit_conversion: { from_on_hand: quantity, to_on_hand: quantity, pieces_per_from_unit: quantity, pieces_per_to_unit: { ...quantity, sample: '8' }, quantity_converted: quantity },
  pos_markup_price: { cost, markup_percent: figure({ most: 1000 }) },
  pos_x_reading: { ...sold, reading_date: day, cashier: name },
  pos_daily_sales_status_report: { ...sold, report_date: day },
  pos_cashier_sales_status_report: { ...sold, report_date: day, cashier: name },
  pos_sales_per_cashier_report: { ...sold, from_date: day, to_date: day },
  pos_payment_type_report: { ...sold, report_date: day },
  pos_transaction_list_report: { ...sold, report_date: day },
  pos_product_sales_report: { ...sold, report_date: day },
  pos_credit_charge_report: { sales },
  biz_purchase_order: paper,
  biz_receiving_report: paper,
  biz_sales_order: paper,
  biz_stock_adjustment: { ...moved, typed_quantity: byName('Sample', quantity) },
  biz_inventory_report: moved,
  biz_supplier_balance_report: { transactions: [{ kind: oneOf('purchase_order', 'received'), supplier: name, lines: [{ item: name, cost, quantity }] }] },
  suite_purchase_order: { lines: [{ unit_price: money, quantity_typed: typed }] },
};

const isFact = (shape) => typeof shape.wrong === 'function';
const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);

/** Facts of this shape with one entry in every list. */
export function sampleOf(shape) {
  if (isFact(shape)) return shape.sample;
  if (Array.isArray(shape)) return shape.map(sampleOf);
  if (shape[EACH]) return { [shape.key]: sampleOf(shape[EACH]) };
  return Object.fromEntries(Object.entries(shape).map(([key, inside]) => [key, sampleOf(inside)]));
}

/** What cannot be right, or may not be: the reasons, in the order the facts are in. */
export function wrongIn(shape, value) {
  if (isFact(shape)) return [shape.wrong(value)].filter(Boolean);
  if (Array.isArray(shape) ? !Array.isArray(value) : !isObject(value)) return ['factNoList'];
  return [...new Set(insideOf(shape, value).flatMap(([, inside, each]) => wrongIn(inside, each)))];
}

/** The same facts with every wrong one set right, except those with the reason `left`. */
export function setRight(shape, value, left) {
  const [reason] = isFact(shape) ? wrongIn(shape, value) : [];
  if (isFact(shape)) return reason && reason !== left ? shape.sample : value;
  if (Array.isArray(shape) ? !Array.isArray(value) : !isObject(value)) return left === 'factNoList' ? value : sampleOf(shape);
  const inside = insideOf(shape, value).map(([key, each, one]) => [key, setRight(each, one, left)]);
  return Array.isArray(shape) ? inside.map(([, one]) => one) : { ...value, ...Object.fromEntries(inside.filter(([key, one]) => one !== undefined || key in value)) };
}

/** [key, shape, value] of everything one step inside. */
function insideOf(shape, value) {
  if (Array.isArray(shape)) return value.map((each, i) => [i, shape[0], each]);
  if (shape[EACH]) return Object.entries(value).map(([key, each]) => [key, shape[EACH], each]);
  return Object.entries(shape).map(([key, inside]) => [key, inside, value[key]]);
}
