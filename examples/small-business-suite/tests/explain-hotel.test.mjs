import test from 'node:test';
import assert from 'node:assert/strict';
import { registerHooks } from 'node:module';
import { HOTEL, HOTEL_REASONS, moreFacts } from '../web/compare/explain/hotel.mjs';
import { CAUSES } from '../web/compare/explain/hotel-causes.mjs';
import { asText, hasRounding } from '../web/compare/explain/hotel-causes-pick.mjs';
import { Desk } from '../web/compare/explain/hotel-desk.mjs';
import { REASONS } from '../web/compare/explain.mjs';
import { dec } from '../web/engine/decimal.mjs';

// The amounts here were worked out by hand from the written rules. Every name in the facts is made up.
const none = { kind: 'none', percent: '0.00', amount: '0.00' };
const percent = (p) => ({ kind: 'percent', percent: p, amount: '0.00' });
const amount = (a) => ({ kind: 'amount', percent: '0.00', amount: a });
const both = (p, a) => ({ kind: 'percent_then_amount', percent: p, amount: a });
const extras = (beds = 0, breakfasts = 0) => ({ extra_beds: beds, extra_bed_price: '350.00', extra_breakfasts: breakfasts, extra_breakfast_price: '150.00' });
const priced = (rate, beds, breakfasts) => ({ rate_charged: rate, ...extras(beds, breakfasts) });
const offered = (rate, more = {}) => ({ rate, senior_or_pwd: true, general_discount_already: false, ...extras(), ...more });
const promo = (rate, discount, more = {}) => ({ rate, discount, senior_discount_already: false, ...extras(), ...more });

const billed = (more = {}) => {
  const { rooms = ['1120.00'], charges, ...rest } = more;
  return {
    charges: { rooms, amenities: [], other_charges: [], function_rooms: [], packages: [], restaurant: [], ...charges }, payments: [], senior_or_pwd_ids: 0, guests: 1, whole_bill_discount: none,
    vat_rate: '0.12', senior_pwd_rate: '0.20', booking_already_saved: true, ...rest,
  };
};

const line = (kind, total, already = '0.00') => ({ kind, total, already_paid: already });
const spread = (amountPaid, lines, more = {}) => ({ amount_paid: amountPaid, pay_type: 'cash', lines, deposits: [], earlier_payments_from_deposit: [], ...more });

const PIECES = { 1000: 0, 500: 0, 200: 0, 100: 0, 50: 0, 20: 0, 10: 0, 5: 0, 1: 0, 0.25: 0 };
const shift = (id, date, opening, closing, more = {}) => ({
  id, date, opening_counts: { ...PIECES, ...opening }, closing_counts: { ...PIECES, ...closing }, card_slips_amount: '0.00', number_of_checks: 0, checks_amount: '0.00', overage: '0.00', deficit: '0.00', ...more,
});
const closing = (more) => ({
  opening_counts: { ...PIECES, 1000: 2 }, closing_counts: { ...PIECES, 1000: 2 }, payments: [], deposits: [], refunds: [], account_collections: [], card_slips_amount: '0.00', number_of_checks: 0, checks_amount: '0.00', ...more,
});
const night = (id, room, date, rate, more = {}) => ({ line: id, room, date, original_rate: rate, rate_charged: rate, extras: '0.00', senior_or_pwd: false, general_discount: false, amount_paid_so_far: rate, ...more });
const item = (id, name, price, quantity, total) => ({ line: id, item: name, price_after_discount: price, quantity, total });
const booked = (booking, guest, lists) => ({ booking, guest, room_nights: [], amenities: [], function_rooms: [], packages: [], other_charges: [], ...lists });
const paid = (booking, forLine, value, at, inShift, payType = 'cash') => ({ booking, for_line: forLine, pay_type: payType, amount: value, paid_at: at, shift: inShift });
const daily = (shiftOfReport, bookings, payments, more = {}) => ({ shift: shiftOfReport, report_printed_on: shiftOfReport.date, bookings, payments, deposits: [], refunds: [], account_collections: [], ...more });
const summary = (shifts, bookings, payments, more = {}) => ({ from_shift: shifts[0].id, to_shift: shifts.at(-1).id, shifts, bookings, payments, deposits: [], refunds: [], account_collections: [], ...more });

const hall = (id, total) => ({ line: id, room: 'Hall', date: '2021-04-05', total });
const oneHall = (...totals) => summary([shift(5, '2021-04-05', {}, {})], [booked('B1', 'Guest One', { function_rooms: totals.map((total, i) => hall(`F${i}`, total)) })], totals.map((total, i) => paid('B1', `F${i}`, total, '2021-04-05 09:00', 5)));
const twoTowels = [booked('B1', 'Guest One', { amenities: [item('A1', 'Towel', '75.00', 1, '75.00')] }), booked('B2', 'Guest Two', { amenities: [item('A2', 'Towel', '75.00', 1, '75.00')] })];
const twoTowelsPaid = [paid('B1', 'A1', '75.00', '2021-04-05 09:00', 5), paid('B2', 'A2', '75.00', '2021-04-05 10:00', 5)];

/** The day of the long worked example: expected cash 12,525.00. */
const longDay = (printed) => daily(shift(5, '2021-04-05', { 1000: 2 }, { 1000: 12, 200: 2, 50: 1, 20: 1, 5: 1 }), [
  booked('B1', 'Guest One', {
    room_nights: [night('N1', '1', '2021-04-06', '700.00'), night('N2', '1', '2021-04-10', '800.00'), night('N3', '1', '2021-04-05', '3000.00'), night('N4', '1', '2021-04-04', '500.00')],
    amenities: [item('A1', 'Towel', '75.00', 3, '225.00')],
  }),
  booked('B2', 'Guest Two', { packages: [{ line: 'P1', total: '5000.00' }] }),
], [
  paid('B1', 'N1', '700.00', '2021-04-05 09:00', 5), paid('B1', 'N2', '800.00', '2021-04-05 09:00', 5), paid('B1', 'N3', '3000.00', '2021-04-05 09:00', 5), paid('B1', 'N4', '500.00', '2021-04-05 09:00', 5, 'from_deposit'),
  paid('B1', 'A1', '225.00', '2021-04-05 09:00', 5), paid('B2', 'P1', '4000.00', '2021-04-05 11:00', 5), paid('B2', 'P1', '1000.00', '2021-04-05 11:30', 5, 'charge_to_account'),
], { report_printed_on: printed, deposits: ['1000.00'], account_collections: ['800.00'] });

/** Two rooms at 1,120.00, one for a senior, an item, another charge and a deposit: debits 5,400.00 and credits 3,400.00. */
const booksDay = summary([shift(5, '2021-04-05', { 1000: 2 }, { 1000: 5, 50: 1, 10: 3 })], [
  booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1120.00')], amenities: [item('A1', 'Towel', '100.00', 1, '100.00')], other_charges: [{ line: 'O1', total: '560.00' }] }),
  booked('B2', 'Guest Two', { room_nights: [night('N2', '2', '2021-04-05', '1120.00', { rate_charged: '800.00', senior_or_pwd: true, amount_paid_so_far: '800.00' })] }),
], [
  paid('B1', 'N1', '1120.00', '2021-04-05 09:00', 5), paid('B1', 'A1', '100.00', '2021-04-05 09:00', 5), paid('B1', 'O1', '560.00', '2021-04-05 09:00', 5), paid('B2', 'N2', '800.00', '2021-04-05 09:00', 5),
], { deposits: [{ shift: 5, amount: '500.00' }] });

const left = (booking, checkedOut, nights, more = {}) => ({
  booking, status: 'settled', checked_out: checkedOut, room_nights: nights.map(([room, total]) => ({ room, night_total: total })), number_of_room_nights: nights.length, number_of_payments: 1, total_paid: '0.00', vat: '0.00',
  senior_pwd_discount: '0.00', discount: '0.00', ...more,
});
const april = (bookings, to = '2021-04-29') => ({ from_date: '2021-04-01', to_date: to, bookings });
const reference = (payType, value, number) => ({ pay_type: payType, amount: value, reference_code: 'K', reference_number: number });
const owing = (booking, status, payments) => ({ booking, status, checked_out: status === 'open' ? null : '2021-04-10 10:00', payments });
const posted = (value, at = '2021-04-25 15:00') => ({ posted_at: at, amount: value, explanation: 'Collection', bank: '', check_number: '' });

const SENIOR_ROOM = night('N1', '1', '2021-04-05', '1120.00', { rate_charged: '800.00', senior_or_pwd: true, amount_paid_so_far: '800.00' });
const lessForSenior = (...others) => summary([shift(5, '2021-04-05', {}, {})], [booked('B1', 'Guest One', { room_nights: [SENIOR_ROOM], other_charges: others.map((total, i) => ({ line: `O${i}`, total })) })], [paid('B1', 'N1', '704.00', '2021-04-05 09:00', 5)]);

// Each case: [behaviour, facts, some of the earlier figures, some of the suite's figures or null when it gives the same].
const SAME = null;
const CASES = {
  hotel_room_nights: [
    ['A night is the rate with an extra bed and breakfast', { nights: [priced('1500.00', 1, 1)] }, { night_totals: ['2000.00'], rooms_total: '2000.00' }, SAME],
    ['Three nights are three times the price', { nights: Array(3).fill(priced('1500.00', 1, 1)) }, { rooms_total: '6000.00' }, SAME],
    ['Extra breakfasts are held to the number of extra beds', { nights: [priced('1500.00', 1, 3)] }, { breakfasts_charged: ['1'], night_totals: ['2000.00'] }, SAME],
    ['A breakfast without an extra bed is not charged', { nights: [priced('1500.00', 0, 2)] }, { breakfasts_charged: ['0'], night_totals: ['1500.00'] }, SAME],
  ],
  hotel_room_senior_rate: [
    ['VAT comes off first and then 20 percent', { nights: [offered('1120.00'), offered('1500.00'), offered('999.00')] }, { rate_after_discount: ['800.00', '1071.43', '713.57'] }, SAME],
    ['Two nights are rounded one by one', { nights: [offered('1500.00'), offered('1500.00')] }, { rooms_total: '2142.86' }, SAME],
    ['The extra bed kept its full price', { nights: [offered('1120.00', extras(1))] }, { night_totals: ['1150.00'] }, { rate_after_discount: ['800.00'], night_totals: ['1050.00'] }], // 350 / 1.12 x 0.80 = 250.
    ['A night with a promo was refused the discount', { nights: [offered('1500.00', { general_discount_already: true })] }, { rate_after_discount: ['1500.00'] }, { rate_after_discount: ['1071.43'] }],
    ['A night that is not asked for keeps its price', { nights: [offered('1500.00', { senior_or_pwd: false })] }, { rate_after_discount: ['1500.00'] }, SAME],
  ],
  hotel_room_general_discount: [
    ['Ten percent off', promo('1500.00', percent('10.00')), { rate_after_discount: '1350.00', discount_given: '150.00' }, SAME],
    ['An amount off', promo('1500.00', amount('200.00')), { rate_after_discount: '1300.00' }, SAME],
    ['The percent is of the starting price, then the amount', promo('1500.00', both('10.00', '50.00')), { rate_after_discount: '1300.00' }, SAME],
    ['Half a centavo is rounded once', promo('1235.55', percent('5.00')), { rate_after_discount: '1173.77' }, SAME],
    ['There was no floor at zero', promo('400.00', amount('500.00')), { rate_after_discount: '-100.00', discount_given: '500.00' }, { rate_after_discount: '0.00', discount_given: '400.00' }],
    ['A senior room was refused a promo of 30 percent', promo('1500.00', percent('30.00'), { senior_discount_already: true }), { rate_after_discount: '1500.00', discount_given: '0.00' }, { rate_after_discount: '1050.00', discount_given: '450.00' }],
    ['Extras are not discounted', promo('1500.00', percent('10.00'), extras(1, 1)), { night_total: '1850.00' }, SAME],
  ],
  hotel_amenity_discount: [
    ['Ten percent off three pieces', { unit_price: '100.00', quantity: 3, discounts_in_order: [percent('10.00')] }, { price_after_discount: '90.00', line_total: '270.00' }, SAME],
    ['The same discount twice was taken twice', { unit_price: '100.00', quantity: 3, discounts_in_order: [percent('10.00'), percent('10.00')] }, { price_after_discount: '81.00', line_total: '243.00' }, { price_after_discount: '90.00', line_total: '270.00' }],
    ['The piece was rounded before the line', { unit_price: '33.33', quantity: 3, discounts_in_order: [percent('10.00')] }, { price_after_discount: '30.00', line_total: '90.00' }, { line_total: '89.99' }],
    ['An amount off was taken from every piece', { unit_price: '100.00', quantity: 3, discounts_in_order: [amount('20.00')] }, { line_total: '240.00' }, { line_total: '280.00' }],
  ],
  hotel_bill_screen: [
    ['The balance is charges less payments', billed({ rooms: ['3000.00'], charges: { restaurant: ['450.00'] }, payments: ['1000.00'] }), { total_charges: '3450.00', balance: '2450.00' }, SAME],
    ['A senior alone kept paying the VAT', billed({ senior_or_pwd_ids: 1 }), { senior_pwd_discount: '200.00', balance: '920.00' }, { senior_pwd_discount: '200.00', balance: '800.00' }],
    ['One senior of two guests', billed({ senior_or_pwd_ids: 1, guests: 2 }), { senior_pwd_discount: '100.00', balance: '1020.00' }, { balance: '960.00' }],
    ['One senior of three guests', billed({ senior_or_pwd_ids: 1, guests: 3 }), { senior_pwd_discount: '66.67', balance: '1053.33' }, {}],
    ['The general discount was not taken off before the senior one', billed({ senior_or_pwd_ids: 1, whole_bill_discount: amount('112.00') }), { discount: '112.00', senior_pwd_discount: '200.00', balance: '808.00' }, { discount: '0.00', balance: '800.00' }],
    ['A new booking lost its discount twice', billed({ rooms: ['6000.00'], whole_bill_discount: amount('500.00'), booking_already_saved: false }), { balance: '5000.00' }, { balance: '5500.00' }],
    ['With no guests the senior discount failed and the general one came off twice', billed({ rooms: ['6000.00'], whole_bill_discount: amount('500.00'), senior_or_pwd_ids: 1, guests: 0 }), { senior_pwd_discount: '0.00', balance: '5000.00' }, { discount: '0.00', senior_pwd_discount: '1071.43' }],
    ['A percent and an amount were both taken whatever the kind', billed({ rooms: ['6000.00'], whole_bill_discount: { kind: 'amount', percent: '10.00', amount: '50.00' } }), { discount: '650.00' }, { discount: '50.00' }],
    ['An amount above the largest charge goes on to the next one', billed({ rooms: ['300.00', '200.00'], whole_bill_discount: amount('400.00') }), { discount: '400.00', balance: '100.00' }, SAME],
    ['An amount above the whole bill stopped nowhere', billed({ rooms: ['300.00'], whole_bill_discount: amount('400.00') }), { discount: '400.00', balance: '-100.00' }, { discount: '300.00', balance: '0.00' }],
    ['A percent and then an amount', billed({ rooms: ['6000.00'], whole_bill_discount: both('10.00', '50.00') }), { discount: '650.00', balance: '5350.00' }, SAME],
    ['Half a centavo of the seniors in a group went down on the screen too', billed({ rooms: ['1505.14'], payments: ['500.00'], whole_bill_discount: percent('10.00'), senior_or_pwd_ids: 3, guests: 5 }), { discount: '150.51', senior_pwd_discount: '161.26', balance: '693.37' }, {}],
    ['The same bill as a new booking', billed({ rooms: ['1505.14'], payments: ['500.00'], whole_bill_discount: percent('10.00'), senior_or_pwd_ids: 3, guests: 5, booking_already_saved: false }), { senior_pwd_discount: '0.00', balance: '704.11' }, {}],
  ],
  hotel_bill_saved: [
    ['All kinds of charges with a deduction', billed({ rooms: ['3000.00'], charges: { amenities: ['225.00'], other_charges: ['-200.00'], packages: ['28500.00'] } }), { total_charges: '31525.00', final_charge: '31525.00', settle_allowed: 'no' }, {}],
    ['VAT inside the price', billed(), { vat: '120.00' }, SAME],
    ['VAT inside 1,250.00', billed({ rooms: ['1250.00'] }), { vat: '133.93' }, SAME],
    ['VAT after a general discount', billed({ rooms: ['1500.00'], whole_bill_discount: percent('10.00') }), { vat: '144.64', final_charge: '1350.00', folio_balance: '1500.00' }, { vat: '144.64', folio_balance: '1350.00' }],
    ['Extra digits were cut off', billed({ rooms: ['1234.56'], whole_bill_discount: percent('10.00') }), { discount: '123.45', final_charge: '1111.11' }, { discount: '123.46', final_charge: '1111.10' }],
    ['The printed balance knew nothing of the general discount', billed({ whole_bill_discount: amount('112.00'), payments: ['1008.00'] }), { folio_balance: '112.00', settle_allowed: 'no' }, { folio_balance: '0.00', settle_allowed: 'yes' }],
    ['A senior bill that was paid could not be settled', billed({ senior_or_pwd_ids: 1, payments: ['920.00'] }), { final_charge: '920.00', folio_balance: '0.00', settle_allowed: 'no' }, { final_charge: '800.00', vat: '0.00', folio_balance: '-120.00', settle_allowed: 'no' }],
    ['An overpaid bill was settled without a word', billed({ rooms: ['800.00'], payments: ['1000.00'] }), { settle_allowed: 'yes', folio_balance: '-200.00' }, { settle_allowed: 'no', folio_balance: '-200.00' }],
    ['The general discount came off before the senior one', billed({ senior_or_pwd_ids: 1, whole_bill_discount: amount('112.00') }), { discount: '112.00', vat: '108.00', senior_pwd_discount: '180.00', final_charge: '828.00', folio_balance: '940.00' }, { discount: '0.00', final_charge: '800.00' }],
    ['No guests counted as one', billed({ senior_or_pwd_ids: 1, guests: 0 }), { senior_pwd_discount: '200.00', final_charge: '920.00' }, { senior_pwd_discount: '200.00', final_charge: '800.00' }],
    ['A deduction, a part payment and two seniors of three', billed({ rooms: ['1500.00', '1500.00'], charges: { other_charges: ['-200.00'], restaurant: ['450.00'] }, payments: ['500.00', '250.50'], senior_or_pwd_ids: 2, guests: 3 }), { total_charges: '3250.00', vat: '348.21', senior_pwd_discount: '386.90', final_charge: '2863.10', total_paid: '750.50', folio_balance: '2112.60', settle_allowed: 'no' }, { total_charges: '3250.00', vat: '114.39', final_charge: '2592.87', total_paid: '750.50' }],
    ['Half a centavo in the senior discount goes up', billed({ rooms: ['1000.02'], senior_or_pwd_ids: 1 }), { senior_pwd_discount: '178.58' }, {}],
    ['The discount was cut and the rest rounded', billed({ rooms: ['1234.56'], senior_or_pwd_ids: 1, whole_bill_discount: percent('10.00') }), { discount: '123.45', vat: '119.05', senior_pwd_discount: '198.41', final_charge: '912.70' }, {}],
    ['Half a centavo of the seniors in a group went down', billed({ rooms: ['1505.14'], senior_or_pwd_ids: 3, guests: 5 }), { senior_pwd_discount: '161.26', final_charge: '1343.88' }, {}],
    ['A deduction from what only a senior pays takes off no VAT', billed({ charges: { other_charges: ['-112.00'] }, senior_or_pwd_ids: 1 }), { vat: '108.00' }, { vat: '0.00', final_charge: '688.00' }],
    ['A deduction beside a senior and a charge with VAT takes its share from each', billed({ rooms: ['1120.00', '-96.00'], charges: { other_charges: ['1120.00'] }, senior_or_pwd_ids: 1 }), { vat: '229.71' }, { vat: '114.00', final_charge: '1824.00' }],
    ['A business that is not registered has no VAT to show or to take off', billed({ charges: { other_charges: ['-112.00'] }, senior_or_pwd_ids: 1, vat_rate: '0.00' }), { vat: '0.00', senior_pwd_discount: '201.60' }, { vat: '0.00', senior_pwd_discount: '224.00', final_charge: '784.00' }],
  ],
  hotel_agent_share: [
    ['Percent of the charges and an amount', { total_charges: '6000.00', agent_percent: '5.00', agent_amount: '100.00' }, { share_on_screen: '400.00', share_saved: '400.00' }, SAME],
    ['The saved share lost its last digit', { total_charges: '1234.56', agent_percent: '5.00', agent_amount: '0.00' }, { share_on_screen: '61.73', share_saved: '61.72' }, { share_on_screen: '61.73', share_saved: '61.73' }],
    ['A share with five decimals was cut', { total_charges: '4312.55', agent_percent: '6.50', agent_amount: '25.00' }, { share_on_screen: '305.32', share_saved: '305.31' }, { share_on_screen: '305.32', share_saved: '305.32' }],
  ],
  hotel_package_total: [
    ['Extra guests on top of the price', { packages: [{ price: '25000.00', extra_guests: 10, price_per_extra_guest: '350.00' }, { price: '25000.00', extra_guests: 0, price_per_extra_guest: '350.00' }] }, { package_totals: ['28500.00', '25000.00'], packages_total: '53500.00' }, SAME],
  ],
  hotel_other_charges: [
    ['A charge and a deduction', { charges: [{ quantity: 2, price: '150.00' }, { quantity: 1, price: '-200.00' }] }, { charge_totals: ['300.00', '-200.00'], charges_total: '100.00' }, SAME],
    ['A price with three decimals was taken and cut', { charges: [{ quantity: 3, price: '33.335' }] }, { charge_totals: ['100.00'], charges_total: '100.00' }, { charge_totals: null, charges_total: '0.00' }],
  ],
  hotel_payment_spread: [
    ['A payment fills the lines one by one and the rest is change', spread('2500.00', [line('room_night', '1000.00'), line('room_night', '1000.00'), line('amenity', '225.00')]), { amount_needed: '2225.00', payment_per_line: ['1000.00', '1000.00', '225.00'], change: '275.00' }, { accepted: 'yes', payment_per_line: null, change: '275.00' }],
    ['A line reached after the money ended got a payment of nothing', spread('1500.00', [line('room_night', '1000.00'), line('room_night', '1000.00'), line('amenity', '225.00')]), { payment_per_line: ['1000.00', '500.00', '0.00'], paid_so_far_per_line: ['1000.00', '500.00', '0.00'] }, { change: '0.00' }],
    ['Rooms came first, whatever order the lines were chosen in', spread('1000.00', [line('package', '900.00'), line('room_night', '1000.00')]), { payment_per_line: ['0.00', '1000.00'] }, {}],
    ['A deduction was left out of the change', spread('1000.00', [line('room_night', '1000.00'), line('other_charge', '-200.00')]), { amount_needed: '800.00', payment_per_line: ['1000.00', 'blank'], change: '0.00' }, { amount_needed: '800.00', change: '200.00' }],
    ['More than the deposit is refused', spread('600.00', [line('room_night', '1000.00')], { pay_type: 'from_deposit', deposits: ['2000.00'], earlier_payments_from_deposit: ['1500.00'] }), { accepted: 'no', deposit_available: '500.00' }, SAME],
    ['Within the deposit is taken', spread('500.00', [line('room_night', '1000.00')], { pay_type: 'from_deposit', deposits: ['2000.00'], earlier_payments_from_deposit: ['1500.00'] }), { accepted: 'yes', payment_per_line: ['500.00'] }, { accepted: 'yes', amount_needed: '1000.00' }],
    ['Two kinds of line paid in part, with one already begun', spread('700.00', [line('package', '900.00'), line('amenity', '225.00', '25.00'), line('room_night', '1000.00', '600.00')]), { amount_needed: '1500.00', payment_per_line: ['100.00', '200.00', '400.00'], paid_so_far_per_line: ['100.00', '225.00', '1000.00'], change: '0.00' }, { accepted: 'yes', amount_needed: '1500.00', payment_per_line: null, change: '0.00' }],
    ['A payment of nothing does nothing', spread('', [line('room_night', '1000.00')]), { payment_per_line: ['blank'], paid_so_far_per_line: ['0.00'], change: 'blank' }, { amount_needed: '1000.00' }],
    ['A card payment above what is owed was taken', spread('1200.00', [line('room_night', '1000.00')], { pay_type: 'credit_card' }), { accepted: 'yes', change: '200.00' }, { accepted: 'no', change: null }],
    ['A line paid in full is passed over, and the money ends at the first', spread('1000.00', [line('room_night', '1300.00'), line('room_night', '900.00', '900.00'), line('amenity', '80.00'), line('package', '5000.00', '1000.00')]), {
      amount_needed: '5380.00', payment_per_line: ['1000.00', 'blank', '0.00', '0.00'], paid_so_far_per_line: ['1000.00', '900.00', '0.00', '1000.00'], change: '0.00',
    }, { accepted: 'yes', amount_needed: '5380.00', change: '0.00' }],
    ['The deposit was held against what was typed, not what was needed', spread('700.00', [line('room_night', '400.00')], { pay_type: 'from_deposit', deposits: ['600.00'] }), { accepted: 'no', amount_needed: '400.00', deposit_available: '600.00' }, { accepted: 'no', deposit_available: '600.00' }],
  ],
  hotel_deposit_balance: [
    ['A deposit was returned twice', { events: [{ what: 'deposit', amount: '1000.00' }, { what: 'payment_from_deposit', amount: '600.00' }, { what: 'return_deposit' }, { what: 'return_deposit' }] }, { deposit: '1000.00', remaining_deposit: '-400.00', refund_total: '800.00', each_refund: ['400.00', '400.00'] }, { remaining_deposit: '0.00', refund_total: '400.00', each_refund: ['400.00'] }],
    ['A payment above the deposit is refused', { events: [{ what: 'deposit', amount: '2000.00' }, { what: 'payment_from_deposit', amount: '1500.00' }, { what: 'payment_from_deposit', amount: '600.00' }] }, { remaining_deposit: '500.00' }, SAME],
    ['Nothing left still made a refund of nothing', { events: [{ what: 'return_deposit' }] }, { each_refund: ['0.00'] }, { each_refund: [] }],
    ['A refund of a payment leaves the deposit alone', { events: [{ what: 'deposit', amount: '1000.00' }, { what: 'refund_a_payment', amount: '300.00' }] }, { remaining_deposit: '1000.00', refund_total: '300.00' }, SAME],
    ['A deposit was returned in full after a payment from it was given back, and then once more', { events: [{ what: 'deposit', amount: '1500.00' }, { what: 'payment_from_deposit', amount: '600.00' }, { what: 'refund_a_payment', amount: '600.00' }, { what: 'return_deposit' }, { what: 'return_deposit' }] }, {
      remaining_deposit: '-900.00', refund_total: '2400.00', each_refund: ['600.00', '900.00', '900.00'],
    }, { remaining_deposit: '0.00', refund_total: '1500.00', each_refund: ['600.00', '900.00'] }],
  ],
  hotel_open_balance: [
    ['The list knew nothing of the senior discount', billed({ senior_or_pwd_ids: 1, payments: ['920.00'] }), { balance: '200.00', check_out_allowed: 'no' }, { balance: '-120.00', check_out_allowed: 'no' }],
    ['The list knew nothing of the restaurant', billed({ rooms: ['3000.00'], charges: { restaurant: ['450.00'] }, payments: ['3000.00'] }), { total_charge: '3000.00', check_out_allowed: 'yes' }, { total_charge: '3450.00', balance: '450.00', check_out_allowed: 'no' }],
    ['A paid bill lets the guest leave', billed({ payments: ['1120.00'] }), { balance: '0.00', check_out_allowed: 'yes' }, SAME],
  ],
  hotel_guest_receivable: [
    ['Credit less what was collected', { payments: [{ pay_type: 'charge_to_account', amount: '3000.00' }, { pay_type: 'charge_to_account', amount: '1500.00' }, { pay_type: 'cash', amount: '700.00' }], collections: ['2000.00'] }, { balance: '-2500.00' }, SAME],
    ['More could be collected than was owed', { payments: [{ pay_type: 'charge_to_account', amount: '500.00' }], collections: ['800.00'] }, { balance: '300.00' }, { balance: '0.00' }],
  ],
  hotel_registration_card: [
    ['The highest rate was shown as the price', { nights: [['2021-04-05', '1500.00'], ['2021-04-06', '1200.00']].map(([date, rate]) => ({ room: '1', date, rate_charged: rate, extra_bed_amount: '0.00' })) }, { rooms: [{ room: '1', from: '2021-04-05', to: '2021-04-07', nights: '2', rate: '1500.00', total: '2700.00' }] }, { rooms: [{ room: '1', from: '2021-04-05', to: '2021-04-07', nights: '2', rate: 'blank', total: '2700.00' }] }],
    ['Extra beds were left out', { nights: [['2021-04-05', '1500.00'], ['2021-04-06', '1200.00']].map(([date, rate]) => ({ room: '1', date, rate_charged: rate, extra_bed_amount: '350.00' })) }, { grand_total: '2700.00' }, { grand_total: '3400.00' }],
    ['Nights apart print as one stay, over the end of a month too', { nights: ['2021-04-30', '2021-04-26'].map((date) => ({ room: '1', date, rate_charged: '1500.00', extra_bed_amount: '0.00' })) }, { rooms: [{ room: '1', from: '2021-04-26', to: '2021-05-01', nights: '2', rate: '1500.00', total: '3000.00' }] }, SAME],
  ],
  hotel_shift_close: [
    ['What should be there', closing({ payments: [{ pay_type: 'cash', amount: '5600.00' }, { pay_type: 'charge_to_account', amount: '900.00' }, { pay_type: 'from_deposit', amount: '300.00' }], account_collections: ['1000.00'], deposits: ['500.00'], refunds: ['400.00'], closing_counts: { ...PIECES, 1000: 8, 500: 1, 100: 1, 50: 1 } }), { beginning: '2000.00', payments_received: '6600.00', expected_on_hand: '8700.00', actual_count: '8650.00', deficit: '50.00', overage: '0.00' }, { payments_received: '5600.00', expected_on_hand: '8700.00', actual_count: '8650.00', deficit: '50.00' }],
    ['The number of cheques was saved for their amount', closing({ payments: [{ pay_type: 'check', amount: '5000.00' }], number_of_checks: 2, checks_amount: '5000.00' }), { expected_on_hand: '7000.00', actual_count: '7000.00', deficit: '0.00', saved_check_total: '2.00' }, { expected_on_hand: '2000.00', actual_count: '2000.00', deficit: '0.00', saved_check_total: '5000.00' }],
    ['Figures left blank count as nothing', closing({ payments: [{ pay_type: 'cash', amount: '' }], deposits: [''], card_slips_amount: '', number_of_checks: null, checks_amount: '' }), { payments_received: '0.00', deposits: '0.00', expected_on_hand: '2000.00', actual_count: '2000.00', saved_card_total: '0.00', saved_check_total: '0.00' }, SAME],
    ['Centavos that cannot be counted make a shortage', closing({ payments: [{ pay_type: 'cash', amount: '678.57' }], closing_counts: { ...PIECES, 1000: 2, 500: 1, 100: 1, 50: 1, 20: 1, 5: 1, 1: 3, 0.25: 2 } }), { deficit: '0.07' }, SAME],
  ],
  hotel_daily_cash_report: [
    ['The long day adds up to 12,525.00', longDay('2021-04-05'), { room_advance_column: '0.00', room_table_total: '3500.00', total_sales: '8725.00', advance_payments: '1500.00', running_total: '12525.00' }, { credit_total: '1000.00', by_deposit_total: '500.00', running_total: '12525.00', room_table_total: null }],
    ['Printed a day later the advance showed twice', longDay('2021-04-06'), { room_advance_column: '700.00', total_sales: '9425.00', running_total: '12525.00' }, { running_total: '12525.00' }],
    ['Two equal payments counted once', daily(shift(5, '2021-04-05', { 1000: 2 }, { 1000: 2, 100: 1, 50: 1 }), twoTowels, twoTowelsPaid), { amenity_total: '75.00', deficit_or_overage: '-75.00' }, { deficit_or_overage: '0.00' }],
    ['Money after midnight for a later night was missing', daily(shift(5, '2021-04-05', {}, { 1000: 1, 500: 1 }), [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-07', '1500.00')] })], [paid('B1', 'N1', '1500.00', '2021-04-06 01:00', 5)]), { running_total: '0.00', deficit_or_overage: '-1500.00' }, { running_total: '1500.00', deficit_or_overage: '0.00' }],
    ['The same money for the night that began is counted', daily(shift(5, '2021-04-05', {}, { 1000: 1, 500: 1 }), [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-06', '1500.00')] })], [paid('B1', 'N1', '1500.00', '2021-04-06 01:00', 5)], { report_printed_on: '2021-04-06' }), { room_amount_column: '1500.00', running_total: '1500.00' }, {}],
    ['A payment on a charge taken off later was missing', daily(shift(5, '2021-04-05', {}, { 1000: 1 }), [booked('B1', 'Guest One', {})], [paid('B1', 'GONE', '1000.00', '2021-04-05 09:00', 5)]), { running_total: '0.00' }, { running_total: '1000.00' }],
    ['Cheques made a false shortage', daily(shift(5, '2021-04-05', { 1000: 2 }, { 1000: 2 }, { number_of_checks: 2, checks_amount: '5000.00' }), [booked('B1', 'Guest One', { packages: [{ line: 'P1', total: '5000.00' }] })], [paid('B1', 'P1', '5000.00', '2021-04-05 09:00', 5, 'check')]), { deficit_or_overage: '4998.00' }, { deficit_or_overage: '0.00' }],
    ['A later payment changed the printed balance of a package', daily(shift(5, '2021-04-05', {}, { 1000: 10 }), [booked('B1', 'Guest One', { packages: [{ line: 'P1', total: '28500.00' }] })], [paid('B1', 'P1', '10000.00', '2021-04-05 09:00', 5), paid('B1', 'P1', '5000.00', '2021-04-07 09:00', 7)]), { package_rows: [{ guest: 'Guest One', total_price: '28500.00', paid_outside_shift: '5000.00', paid_in_shift: '10000.00', balance: '13500.00' }] }, { package_rows: null }],
    ['Two equal charges of one guest were taken for one', daily(shift(5, '2021-04-05', {}, { 100: 3 }), [booked('B1', 'Guest One', { other_charges: [{ line: 'O1', total: '150.00' }, { line: 'O2', total: '150.00' }] })], ['O1', 'O2'].map((id) => paid('B1', id, '150.00', '2021-04-05 09:00', 5))), { package_paid_in_shift: '150.00', running_total: '150.00' }, { running_total: '300.00' }],
    ['Credit sales had one row for each guest', daily(shift(5, '2021-04-05', {}, {}), [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1500.00')] }), booked('B2', 'Guest Two', { room_nights: [night('N2', '2', '2021-04-05', '1500.00')] })], [
      paid('B1', 'N1', '500.00', '2021-04-05 09:00', 5, 'charge_to_account'), paid('B2', 'N2', '200.00', '2021-04-05 10:00', 5, 'charge_to_account'), paid('B1', 'N1', '250.00', '2021-04-05 11:00', 5, 'charge_to_account'),
    ]), { credit_rows: [{ guest: 'Guest One', amount: '750.00' }, { guest: 'Guest Two', amount: '200.00' }], credit_total: '950.00' }, {
      credit_rows: [{ guest: 'Guest One', amount: '500.00' }, { guest: 'Guest Two', amount: '200.00' }, { guest: 'Guest One', amount: '250.00' }], credit_total: '950.00',
    }],
    ['A hall had one row for each guest, with the highest rate', daily(shift(5, '2021-04-05', {}, {}), [booked('B1', 'Guest One', { function_rooms: [{ line: 'F1', room: 'Hall', date: '2021-04-05', total: '8000.00' }, { line: 'F2', room: 'Hall', date: '2021-04-06', total: '9000.00' }] }), booked('B2', 'Guest Two', { function_rooms: [{ line: 'F3', room: 'Hall', date: '2021-04-04', total: '7000.00' }] })], [
      paid('B1', 'F1', '3000.00', '2021-04-05 09:00', 5), paid('B1', 'F1', '1000.00', '2021-04-05 10:00', 5), paid('B1', 'F2', '2000.00', '2021-04-05 11:00', 5), paid('B2', 'F3', '700.00', '2021-04-05 12:00', 5),
    ]), { function_advance: '2000.00', function_amount: '4000.00', function_late: '700.00', function_rows: [{ room: 'Hall', guest: 'Guest One', rate: '9000.00', advance: '2000.00', amount: '4000.00', late: '0.00' }, { room: 'Hall', guest: 'Guest Two', rate: '7000.00', advance: '0.00', amount: '0.00', late: '700.00' }] }, { function_rows: null, running_total: '6700.00' }],
    ['Two equal payments ahead were one in the sales and two in the drawer', daily(shift(5, '2021-04-05', {}, { 500: 1, 100: 3 }), [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-06', '1500.00')] })], ['09:00', '15:00'].map((at) => paid('B1', 'N1', '400.00', `2021-04-05 ${at}`, 5)), { report_printed_on: '2021-04-06' }), {
      room_advance_column: '400.00', total_sales: '400.00', advance_payments: '800.00', running_total: '800.00',
    }, { running_total: '800.00' }],
    ['Cash and credit of one amount for one night were one payment', daily(shift(5, '2021-04-05', {}, { 500: 1, 100: 1 }), [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1200.00')] })], ['cash', 'charge_to_account'].map((type) => paid('B1', 'N1', '600.00', '2021-04-05 09:00', 5, type))), {
      room_amount_column: '600.00', credit_total: '600.00', running_total: '0.00',
    }, { credit_total: '600.00', running_total: '600.00' }],
    ['The same room on the same night under two bookings of one guest was one', daily(shift(5, '2021-04-05', {}, { 1000: 1 }), ['B1', 'B2'].map((id) => booked(id, 'Guest One', { room_nights: [night(`N${id}`, '1', '2021-04-05', '500.00')] })), ['B1', 'B2'].map((id) => paid(id, `N${id}`, '500.00', '2021-04-05 09:00', 5))), { room_amount_column: '500.00' }, {}],
    ['Two equal charges nobody had paid were one', daily(shift(5, '2021-04-05', {}, { 50: 1, 20: 1, 5: 1 }), [booked('B1', 'Guest One', { amenities: [item('A1', 'Towel', '75.00', 1, '75.00')], other_charges: ['O1', 'O2'].map((id) => ({ line: id, total: '250.00' })) })], [paid('B1', 'A1', '75.00', '2021-04-05 09:00', 5)]), {
      package_rows: [{ guest: 'Guest One', total_price: '250.00', paid_outside_shift: '0.00', paid_in_shift: '0.00', balance: '250.00' }],
    }, {}],
  ],
  hotel_cash_summary_report: [
    ['The total is cash with the counted difference and the deposits', summary([shift(5, '2021-04-05', {}, {}, { overage: '20.00' }), shift(7, '2021-04-07', {}, {}, { deficit: '50.00' })], [booked('B1', 'Guest One', { packages: [{ line: 'P1', total: '6000.00' }] })], [paid('B1', 'P1', '6000.00', '2021-04-05 09:00', 5)], { deposits: [{ shift: 5, amount: '1000.00' }], refunds: [{ shift: 7, amount: '400.00' }] }), { packages_cash: '6000.00', total_cash: '6570.00' }, { total_deposits: '1000.00', total_refunds: '400.00', total_cash: '6600.00', packages_cash: null }],
    ['A senior discount was repeated for every payment', summary([shift(5, '2021-04-05', {}, { 500: 1, 100: 3 })], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1120.00', { rate_charged: '800.00', senior_or_pwd: true, amount_paid_so_far: '800.00' })] })], [paid('B1', 'N1', '500.00', '2021-04-05 09:00', 5), paid('B1', 'N1', '300.00', '2021-04-05 10:00', 5)]), { room_senior_discount: '-640.00', rooms_cash: '800.00' }, { room_senior_discount: '-200.00', total_cash: '800.00' }],
    ['Equal items are not merged here', summary([shift(5, '2021-04-05', {}, { 100: 1, 50: 1 })], twoTowels, twoTowelsPaid), { amenities_cash: '150.00' }, { total_cash: '150.00' }],
    ['Equal other charges of one guest are merged, also over two shifts', summary([shift(5, '2021-04-05', {}, {}), shift(6, '2021-04-06', {}, {})], [booked('B1', 'Guest One', { other_charges: [{ line: 'O1', total: '150.00' }, { line: 'O2', total: '150.00' }] })], [paid('B1', 'O1', '150.00', '2021-04-05 09:00', 5), paid('B1', 'O2', '150.00', '2021-04-06 09:00', 6)]), { packages_cash: '150.00' }, { total_cash: '300.00' }],
    ['Equal payments in two shifts were one, and a payment of nothing repeated the discount', summary([shift(4, '2021-04-04', {}, {}, { overage: '5.00' }), shift(5, '2021-04-05', {}, {}), shift(6, '2021-04-06', {}, {})], [booked('B1', 'Guest One', {
      room_nights: [night('N1', '1', '2021-04-04', '1500.00', { rate_charged: '1200.00', senior_or_pwd: true, amount_paid_so_far: '700.00' })], packages: [{ line: 'P1', total: '200.00' }], other_charges: [{ line: 'O1', total: '200.00' }],
    })], [
      paid('B1', 'P1', '200.00', '2021-04-04 09:00', 4), paid('B1', 'O1', '200.00', '2021-04-06 09:00', 6), paid('B1', 'N1', '700.00', '2021-04-04 09:00', 4, 'credit_card'), paid('B1', 'N1', '0.00', '2021-04-05 09:00', 5, 'credit_card'),
    ], { deposits: [{ shift: 4, amount: '300.00' }] }), { packages_cash: '200.00', rooms_credit_card: '700.00', room_senior_discount: '-600.00', total_cash: '505.00' }, {}],
  ],
  hotel_accounting_entries_report: [
    ['The entry did not balance', booksDay, { cash_on_hand: '5080.00', senior_discount: '320.00', room_revenue: '2535.71', function_revenue: '500.00', output_vat: '364.29', total_debit: '5400.00', total_credit: '3400.00' }, { cash_on_hand: '3080.00', senior_discount: '200.00', room_revenue: '2000.00', output_vat: '190.71' }],
    ['A shift number that does not exist emptied the cash', summary([shift(5, '2021-04-05', {}, { 1000: 1 }), shift(7, '2021-04-07', {}, { 1000: 2 })], [], []), { cash_on_hand: '0.00' }, {}],
    ['A room half paid had its whole rest shown as discount', summary([shift(5, '2021-04-05', {}, { 500: 1 })], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1500.00', { rate_charged: '1350.00', general_discount: true, amount_paid_so_far: '500.00' })] })], [paid('B1', 'N1', '500.00', '2021-04-05 09:00', 5)]), { promo_discount: '1000.00' }, { promo_discount: null, room_revenue: '1205.36' }],
    ['Deposits, credit, cards and cheques each have their own place', summary([shift(5, '2021-04-05', { 1000: 1 }, { 1000: 3 }, { card_slips_amount: '300.00', number_of_checks: 2, checks_amount: '700.00', deficit: '20.00' })], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1120.00')], packages: [{ line: 'P1', total: '5600.00' }], amenities: [item('A1', 'Towel', '112.00', 1, '112.00')] })], [
      paid('B1', 'N1', '620.00', '2021-04-05 09:00', 5, 'from_deposit'), paid('B1', 'N1', '500.00', '2021-04-05 10:00', 5), paid('B1', 'A1', '112.00', '2021-04-05 10:00', 5, 'from_deposit'), paid('B1', 'P1', '2240.00', '2021-04-05 11:00', 5, 'charge_to_account'),
    ], { refunds: [{ shift: 5, amount: '100.00' }] }), { cash_on_hand: '3000.00', cash_equivalents: '302.00', guest_ledger: '2240.00', deficit: '20.00', room_revenue: '446.43', function_revenue: '2000.00', output_vat: '293.57', total_debit: '5562.00', total_credit: '2740.00' }, { guest_ledger: '2240.00' }],
    ['An extra bed turned the discount round', summary([shift(5, '2021-04-05', {}, {})], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1120.00', { rate_charged: '800.00', senior_or_pwd: true, extras: '350.00', amount_paid_so_far: '1150.00' })] })], [paid('B1', 'N1', '1150.00', '2021-04-05 09:00', 5)]), { senior_discount: '-30.00' }, { senior_discount: '200.00' }],
    ['Half a centavo that a rough division left just under the half went down', oneHall('1499.26'), { function_revenue: '1338.62', output_vat: '160.64' }, { function_revenue: '1338.62', output_vat: '160.64' }],
    ['Half a centavo that a rough division kept went up', oneHall('1500.38'), { function_revenue: '1339.63', output_vat: '160.75' }, { function_revenue: '1339.62', output_vat: '160.76' }],
    ['A deduction lowers the income and its VAT', summary([shift(5, '2021-04-05', {}, {})], [booked('B1', 'Guest One', { other_charges: [{ line: 'O1', total: '1120.00' }, { line: 'O2', total: '-112.00' }] })], [paid('B1', 'O1', '1008.00', '2021-04-05 09:00', 5)]), { function_revenue: '900.00', output_vat: '108.00' }, { function_revenue: '900.00', output_vat: '108.00' }],
    ['Two half centavos went down, and the overage is a credit', summary([shift(5, '2021-04-05', {}, {}, { overage: '5.00' })], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1000.30')], other_charges: [{ line: 'O1', total: '280.14' }] })], [paid('B1', 'N1', '1000.30', '2021-04-05 09:00', 5), paid('B1', 'O1', '280.14', '2021-04-05 09:00', 5)]), {
      overage: '5.00', room_revenue: '893.12', function_revenue: '250.12', output_vat: '137.20', total_credit: '1285.44',
    }, {}],
    ['A payment of nothing brought the whole night in', summary([shift(5, '2021-04-05', {}, {})], [booked('B1', 'Guest One', { room_nights: [night('N1', '1', '2021-04-05', '1500.00', { rate_charged: '1350.00', general_discount: true, amount_paid_so_far: '0.00' })] })], [paid('B1', 'N1', '0.00', '2021-04-05 09:00', 5)]), { promo_discount: '1500.00', room_revenue: '1339.29', output_vat: '160.71' }, {}],
    ['A deduction beside a senior and a charge with VAT lowers the VAT by its share', lessForSenior('1120.00', '-96.00'), { function_revenue: '0.00', output_vat: '120.00' }, { room_revenue: '1000.00', function_revenue: '910.00', output_vat: '114.00' }],
    ['A deduction from a senior alone lowers no VAT', lessForSenior('-96.00'), { output_vat: '120.00' }, { function_revenue: '-96.00', output_vat: '0.00' }],
  ],
  hotel_room_revenue_report: [
    ['The whole stay fell on the day of leaving', { from_date: '2021-05-01', to_date: '2021-05-30', bookings: [left('B1', '2021-05-02 11:00', [['1', '1500.00'], ['1', '1850.00']])] }, { rooms: [{ room: '1', nights: '2', revenue: '3350.00' }] }, { rooms: [{ room: '1', nights: '1', revenue: '1500.00' }] }],
    ['The report failed on the last day of a month', april([left('B1', '2021-04-15 11:00', [['1', '1500.00']])], '2021-04-30'), { rooms: 'blank', total_revenue: 'blank' }, { rooms: [{ room: '1', nights: '1', revenue: '1500.00' }], total_revenue: '1500.00' }],
    ['The last day of February was no better', { from_date: '2021-02-01', to_date: '2021-02-28', bookings: [] }, { total_revenue: 'blank' }, { rooms: [], total_revenue: '0.00' }],
    ['Only settled bookings counted', april([left('B1', '2021-04-15 11:00', [['1', '1500.00']], { status: 'checked_out_not_settled' }), left('B2', '2021-04-29 23:50', [['2', '1000.00']])]), { total_revenue: '1000.00' }, { total_revenue: '2500.00' }],
    ['Leaving at midnight sharp was still the day before', { from_date: '2021-06-03', to_date: '2021-06-09', bookings: [left('B1', '2021-06-10 00:00', [['12', '1450.00']]), left('B2', '2021-06-10 00:01', [['12', '1600.00']])] }, { rooms: [{ room: '12', nights: '1', revenue: '1450.00' }], total_revenue: '1450.00' }, {}],
  ],
  hotel_sales_by_transaction_report: [
    ['Days were nights times payments', april([left('B1', '2021-04-15 11:00', [['1', '1500.00'], ['1', '1500.00']], { number_of_payments: 2, total_paid: '3000.00', vat: '321.43' })]), { rows: [{ booking: 'B1', day_count: '4', paid: '3000.00', vat: '321.43', senior_pwd_discount: '0.00', discount: '0.00' }] }, { total_paid: '3000.00', rows: [{ booking: 'B1', day_count: '2', paid: '3000.00', vat: '321.42', senior_pwd_discount: '0.00', discount: '0.00' }] }], // 160.71 a night.
['A booking without a room was left out, and what else was on its bill is not known', april([left('B1', '2021-04-15 11:00', [], { total_paid: '28500.00', vat: '3053.57' })]), { rows: [], total_paid: '0.00' }, { rows: [{ booking: 'B1', day_count: '0', paid: '28500.00', vat: null, senior_pwd_discount: '0.00', discount: '0.00' }], total_paid: '28500.00', total_vat: null, total_discount: '0.00' }],
    ['The last day of a month is counted, the day after is not', april([left('B1', '2021-04-30 23:59', [['1', '1120.00']], { total_paid: '1120.00', vat: '120.00' }), left('B2', '2021-05-01 00:01', [['2', '1120.00']], { total_paid: '1120.00', vat: '120.00' })], '2021-04-30'), { total_paid: '1120.00', total_vat: '120.00' }, SAME],
    ['How many were seniors is not known, so there is no senior discount and no VAT', april([left('B1', '2021-04-15 11:00', [['1', '1120.00']], { total_paid: '1020.00', vat: '120.00', senior_pwd_discount: '100.00' })]), { total_senior_pwd_discount: '100.00', total_vat: '120.00' }, { total_paid: '1020.00', total_senior_pwd_discount: null, total_vat: null, total_discount: '0.00' }],
    ['A discount comes off the rooms, and the VAT with it', april([left('B1', '2021-04-15 11:00', [['1', '1120.00']], { total_paid: '1000.00', vat: '107.14', discount: '120.00' })]), { total_discount: '120.00' }, { total_paid: '1000.00', total_senior_pwd_discount: '0.00', total_vat: '107.14', total_discount: '120.00' }],
    ['A discount above the listed rooms was for something that is not listed', april([left('B1', '2021-04-15 11:00', [['1', '1120.00']], { total_paid: '3000.00', vat: '321.43', discount: '1500.00' })]), { total_discount: '1500.00', total_vat: '321.43' }, { total_paid: '3000.00', total_vat: null, total_discount: null }],
    ['Two guests one after the other in a room', april([left('B1', '2021-04-15 11:00', [['1', '1120.00']], { total_paid: '1120.00', vat: '120.00' }), left('B2', '2021-04-16 11:00', [['1', '1120.00']], { total_paid: '1120.00', vat: '120.00' })]), { total_paid: '2240.00' }, SAME],
    ['Leaving at midnight sharp was counted with the day before', april(['2021-04-30 00:00', '2021-04-30 00:01'].map((at, i) => left(`B${i}`, at, [[`${i}`, '1120.00']], { total_paid: '1120.00', vat: '120.00' }))), { total_paid: '1120.00', total_vat: '120.00' }, { rows: [], total_paid: '0.00', total_vat: '0.00' }],
    ['Payments of nothing counted as days', april([left('B1', '2021-04-15 11:00', [['1', '1120.00'], ['1', '1120.00'], ['1', '1120.00']], { number_of_payments: 3, total_paid: '2000.00', vat: '360.00' })]), { rows: [{ booking: 'B1', day_count: '9', paid: '2000.00', vat: '360.00', senior_pwd_discount: '0.00', discount: '0.00' }] }, { total_paid: '2000.00' }],
  ],
  hotel_statement_of_account: [
    ['Payments from a deposit were taken for credit', { bookings: [owing('B1', 'settled', [reference('charge_to_account', '3000.00', '1')]), owing('B2', 'settled', [reference('from_deposit', '500.00', '2')])], collections: [posted('2000.00')] }, { rows_shown: '2', debits: '2000.00', credits: '500.00', balance: '1500.00' }, { rows_shown: '2', debits: '2000.00', credits: '3000.00', balance: '-1000.00' }],
    ['Equal rows were printed once', { bookings: [owing('B1', 'settled', [reference('from_deposit', '1500.00', '1'), reference('from_deposit', '1500.00', '1')])], collections: [] }, { rows_shown: '1', credits: '1500.00' }, { rows_shown: '0', credits: '0.00' }],
    ['A booking still open was left out', { bookings: [owing('B1', 'open', [reference('charge_to_account', '1500.00', '1'), reference('from_deposit', '100.00', '1')])], collections: [] }, { rows_shown: '0', balance: '0.00' }, { rows_shown: '1', balance: '-1500.00' }],
    ['Equal rows were one within a booking and not over two', { bookings: [owing('B1', 'settled', [reference('from_deposit', '500.00', 'NA'), reference('from_deposit', '500.00', 'NA')]), owing('B2', 'settled', [reference('from_deposit', '500.00', 'NA')])], collections: [posted('800.00', '2021-04-25 15:00'), posted('800.00', '2021-04-26 15:00')] }, { rows_shown: '4', debits: '1600.00', credits: '1000.00', balance: '600.00' }, {}],
  ],
  hotel_event_contract: [
    ['Only the event counted, with its payments', {
      packages: [{ price: '25000.00', extra_guests: 10, price_per_extra_guest: '350.00' }], function_rooms: [{ total: '8000.00' }], other_charges: [{ quantity: 2, price: '150.00' }],
      payments: [{ for: 'package', amount: '10000.00', reference_number: '1' }, { for: 'room_night', amount: '1500.00', reference_number: '2' }],
    }, { total: '36800.00', paid: '10000.00', balance: '26800.00', paid_per_reference: [{ reference_number: '1', amount: '10000.00' }] }, { packages: '28500.00', function_rooms: '8000.00', other_charges: '300.00', total: '38300.00', paid: '11500.00', balance: '26800.00' }],
    ['Payments with one number were one row', { packages: [{ price: '25000.00', extra_guests: 0, price_per_extra_guest: '0.00' }], function_rooms: [], other_charges: [], payments: [{ for: 'package', amount: '100.00', reference_number: 'NA' }, { for: 'package', amount: '200.00', reference_number: 'NA' }] }, { paid: '300.00', paid_per_reference: [{ reference_number: 'NA', amount: '300.00' }] }, { paid: '300.00', paid_per_reference: [{ reference_number: 'NA', amount: '100.00' }, { reference_number: 'NA', amount: '200.00' }] }],
  ],
};

const COUNTS = {
  hotel_room_nights: 4, hotel_room_senior_rate: 5, hotel_room_general_discount: 7, hotel_amenity_discount: 4, hotel_bill_screen: 13, hotel_bill_saved: 17, hotel_agent_share: 3, hotel_package_total: 1, hotel_other_charges: 2,
  hotel_payment_spread: 11, hotel_deposit_balance: 5, hotel_open_balance: 3, hotel_guest_receivable: 2, hotel_registration_card: 3, hotel_shift_close: 4, hotel_daily_cash_report: 15, hotel_cash_summary_report: 5,
  hotel_accounting_entries_report: 12, hotel_room_revenue_report: 5, hotel_sales_by_transaction_report: 9, hotel_statement_of_account: 4, hotel_event_contract: 2,
};

test('Every hotel calculation is there and has its worked examples', () => {
  assert.equal(Object.keys(HOTEL).length, 22);
  assert.deepEqual(Object.keys(HOTEL).sort(), Object.keys(CASES).sort());
  assert.deepEqual(Object.fromEntries(Object.entries(CASES).map(([calc, cases]) => [calc, cases.length])), COUNTS);
});

const freeze = (value) => {
  if (value && typeof value === 'object') Object.values(Object.freeze(value)).forEach(freeze);
  return value;
};
const some = (answer, wanted) => Object.fromEntries(Object.keys(wanted).map((field) => [field, answer[field]]));

for (const [calc, cases] of Object.entries(CASES)) {
  for (const [behaviour, facts, earlier, suite] of cases) {
    test(`${calc}: ${behaviour}`, async () => {
      const answer = await HOTEL[calc](freeze(facts));
      assert.deepEqual(some(answer.earlier, earlier), earlier);
      if (suite === SAME) assert.deepEqual([some(answer.suite, earlier), some(answer.reasons, earlier)], [earlier, some({}, earlier)]);
      else assert.deepEqual(some(answer.suite, suite), suite);
      mustExplain(answer);
    });
  }
}

function mustExplain({ earlier, suite, reasons }) {
  assert.ok(Object.keys(earlier).length > 0);
  const fields = Object.keys(suite);
  assert.deepEqual(Object.keys(earlier).filter((field) => !fields.includes(field)), []);
  for (const field of fields) {
    const isSame = JSON.stringify(earlier[field]) === JSON.stringify(suite[field]);
    if (isSame) assert.equal(reasons[field], undefined, field);
    else assert.ok(HOTEL_REASONS[reasons[field]]?.text, field);
  }
}

const off = (kind, p, a) => ({ kind, percent: p, amount: a });
const seniors = (ids, guests, more = {}) => billed({ senior_or_pwd_ids: ids, guests, ...more });
const oneDay = (bookings, payments, shiftMore = {}, more = {}) => daily(shift(5, '2021-04-05', {}, {}, shiftMore), bookings, payments, more);
const room = (more = {}) => night('N1', '1', '2021-04-05', '1120.00', more);
const seniorRoom = (date, more = {}) => night('N1', '1', date, '1120.00', { rate_charged: '800.00', senior_or_pwd: true, amount_paid_so_far: '800.00', ...more });
const promoRoom = (date) => night('N1', '1', date, '1120.00', { rate_charged: '1008.00', general_discount: true, amount_paid_so_far: '1008.00' });
const days = (from, to, bookings, payments, more = {}) => summary([shift(from, '2021-04-05', {}, {}), shift(to, '2021-04-06', {}, {})], bookings, payments, more);
const oneDayBooks = (bookings, payments, more = {}) => summary([shift(5, '2021-04-05', {}, {})], bookings, payments, more);
const ofRoom = (value, at = '2021-04-05 09:00', inShift = 5, payType = 'cash') => paid('B1', 'N1', value, at, inShift, payType);
const inRoom = (line) => [booked('B1', 'Guest One', { room_nights: [line] })];
const contract = (more) => ({ packages: [], function_rooms: [{ total: '8000.00' }], other_charges: [], payments: [], ...more });
const forHall = (value, number) => ({ for: 'function_room', amount: value, reference_number: number });
const onePiece = (discounts, quantity = 1, price = '100.00') => ({ unit_price: price, quantity, discounts_in_order: discounts });
const guestRooms = (nights) => ({ nights: nights.map(([date, rate, bed = '0.00']) => ({ room: '1', date, rate_charged: rate, extra_bed_amount: bed })) });
const april15 = (more, nights = [['1', '1120.00']]) => april([left('B1', '2021-04-15 11:00', nights, more)]);
const oneAccount = (payments, collections, status = 'settled') => ({ bookings: [owing('B1', status, payments)], collections });

// Each case: [calculation, what the facts are about, facts, the reasons of the fields that differ]. The facts leave the other causes out, or put two together.
const WHY = [
  ['hotel_room_senior_rate', 'only a promo that was there first', { nights: [offered('1500.00', { general_discount_already: true })] }, { rate_after_discount: 'better+rounding', night_totals: 'better+rounding', rooms_total: 'better+rounding' }],
  ['hotel_room_senior_rate', 'only an extra bed', { nights: [offered('1120.00', extras(1))] }, { night_totals: 'lawExtras', rooms_total: 'lawExtras' }],
  ['hotel_room_senior_rate', 'a promo and an extra bed', { nights: [offered('1120.00', { general_discount_already: true, ...extras(1) })] }, { rate_after_discount: 'better', night_totals: 'better+lawExtras', rooms_total: 'better+lawExtras' }],
  ['hotel_room_general_discount', 'only a discount above the price', promo('400.00', amount('500.00')), { rate_after_discount: 'floor', discount_given: 'floor', night_total: 'floor' }],
  ['hotel_room_general_discount', 'a promo better than the senior discount, and an extra bed', promo('1500.00', percent('30.00'), { senior_discount_already: true, ...extras(1) }), { rate_after_discount: 'better', discount_given: 'better', night_total: 'better+lawExtras' }],
  ['hotel_cash_summary_report', 'a senior room of another day that kept its VAT', days(5, 6, inRoom(seniorRoom('2021-04-09', { rate_charged: '920.00' })), [ofRoom('800.00')]), { room_senior_discount: 'discountByNight' }],
  ['hotel_amenity_discount', 'two discounts', onePiece([percent('10.00'), percent('10.00')], 3), { price_after_discount: 'lastDiscount', line_total: 'lastDiscount' }],
  ['hotel_amenity_discount', 'an amount off three pieces', onePiece([amount('20.00')], 3), { line_total: 'amountPerCharge' }],
  ['hotel_amenity_discount', 'two amounts off three pieces', onePiece([amount('20.00'), amount('20.00')], 3), { price_after_discount: 'lastDiscount', line_total: 'amountPerCharge+lastDiscount' }],
  ['hotel_amenity_discount', 'a centavo of rounding', onePiece([percent('10.00')], 3, '33.33'), { line_total: 'roundedOnce' }],
  ['hotel_amenity_discount', 'an amount above the price', onePiece([amount('120.00')]), { price_after_discount: 'floor', line_total: 'floor' }],
  ['hotel_amenity_discount', 'no pieces', onePiece([percent('10.00')], 0), { line_total: 'qtyAboveZero' }],
  ['hotel_other_charges', 'three decimals', { charges: [{ quantity: 3, price: '33.335' }] }, { charge_totals: 'twoDecimals', charges_total: 'twoDecimals+rounding' }],
  ['hotel_other_charges', 'a line of nothing', { charges: [{ quantity: 0, price: '50.00' }] }, { charge_totals: 'qtyAboveZero' }],
  ['hotel_other_charges', 'one line of each', { charges: [{ quantity: 0, price: '50.00' }, { quantity: 3, price: '33.335' }] }, { charge_totals: 'qtyAboveZero+twoDecimals', charges_total: 'twoDecimals+rounding' }],
  ['hotel_other_charges', 'both in one line', { charges: [{ quantity: 0, price: '33.335' }] }, { charge_totals: 'qtyAboveZero+twoDecimals' }],

  ['hotel_bill_screen', 'only the VAT of a senior', seniors(1, 1), { balance: 'vatOut' }],
  ['hotel_bill_screen', 'more seniors than guests', seniors(2, 1), { senior_pwd_discount: 'tooManySeniors', balance: 'tooManySeniors' }],
  ['hotel_bill_screen', 'a senior at a function', seniors(1, 1, { rooms: [], charges: { function_rooms: ['1120.00'] } }), { senior_pwd_discount: 'lawCovers', balance: 'lawCovers' }],
  ['hotel_bill_screen', 'a senior and no guests', seniors(1, 0), { senior_pwd_discount: 'noGuests', balance: 'noGuests' }],
  ['hotel_bill_screen', 'a senior on a new booking', seniors(1, 1, { booking_already_saved: false }), { senior_pwd_discount: 'seniorAtOnce', balance: 'seniorAtOnce' }],
  ['hotel_bill_screen', 'a promo on a new booking', billed({ booking_already_saved: false, whole_bill_discount: amount('100.00') }), { balance: 'discountOnce' }],
  ['hotel_bill_screen', 'a senior and a better promo', seniors(1, 1, { whole_bill_discount: amount('500.00') }), { senior_pwd_discount: 'better', balance: 'better' }],
  ['hotel_bill_screen', 'a senior and a deduction', seniors(1, 1, { charges: { other_charges: ['-112.00'] } }), { senior_pwd_discount: 'lawCovers+notOnDeduction', balance: 'vatOut+lawCovers+notOnDeduction' }],
  ['hotel_bill_screen', 'a percent on a deduction', billed({ whole_bill_discount: percent('10.00'), charges: { other_charges: ['-100.00'] } }), { discount: 'notOnDeduction', balance: 'notOnDeduction' }],
  ['hotel_bill_screen', 'a percent left on an amount', billed({ whole_bill_discount: off('amount', '10.00', '50.00') }), { discount: 'discountKind', balance: 'discountKind' }],
  ['hotel_bill_screen', 'an amount above the bill', billed({ whole_bill_discount: amount('2000.00') }), { discount: 'floor', balance: 'floor' }],
  ['hotel_bill_screen', 'three charges with a third of a centavo each', billed({ rooms: ['0.33', '0.33', '0.33'], whole_bill_discount: percent('5.00') }), { discount: 'perCharge', balance: 'perCharge' }],
  ['hotel_bill_screen', 'three senior charges rounded one by one', seniors(1, 3, { rooms: ['100.00', '100.00', '100.00'] }), { senior_pwd_discount: 'perCharge', balance: 'vatOut+perCharge' }],

  ['hotel_bill_saved', 'only extra digits', billed({ rooms: ['1234.56'], whole_bill_discount: percent('10.00') }), { discount: 'perCharge', final_charge: 'perCharge', folio_balance: 'afterDiscounts+perCharge' }],
  ['hotel_bill_saved', 'an amount above the bill', billed({ whole_bill_discount: amount('2000.00') }), { discount: 'floor', vat: 'floor+perCharge', final_charge: 'floor', folio_balance: 'afterDiscounts', settle_allowed: 'afterDiscounts' }],
  ['hotel_bill_saved', 'a percent left on an amount', billed({ whole_bill_discount: off('amount', '10.00', '50.00') }), { discount: 'discountKind', vat: 'discountKind', final_charge: 'discountKind', folio_balance: 'afterDiscounts' }],
  ['hotel_bill_saved', 'a percent on a deduction', billed({ whole_bill_discount: percent('10.00'), charges: { other_charges: ['-100.00'] } }), { discount: 'notOnDeduction', vat: 'notOnDeduction+perCharge', final_charge: 'notOnDeduction', folio_balance: 'afterDiscounts' }],
  ['hotel_bill_saved', 'a deduction beside a senior and a hall', seniors(1, 1, { charges: { function_rooms: ['1120.00'], other_charges: ['-96.00'] } }), {
    vat: 'vatOfSenior+vatOfDeduction+perCharge', senior_pwd_discount: 'lawCovers+notOnDeduction+perCharge', final_charge: 'lawCovers+vatOut+notOnDeduction+perCharge', folio_balance: 'lawCovers+vatOut+notOnDeduction+perCharge',
  }],
  ['hotel_bill_saved', 'only a senior', seniors(1, 1), { vat: 'vatOfSenior', final_charge: 'vatOut', folio_balance: 'vatOut' }],
  ['hotel_bill_saved', 'more seniors than guests', seniors(2, 1), { senior_pwd_discount: 'tooManySeniors', final_charge: 'tooManySeniors', folio_balance: 'tooManySeniors' }],
  ['hotel_bill_saved', 'a senior at a function', seniors(1, 1, { rooms: [], charges: { function_rooms: ['1120.00'] } }), { senior_pwd_discount: 'lawCovers', final_charge: 'lawCovers', folio_balance: 'lawCovers' }],
  ['hotel_bill_saved', 'a restaurant bill not paid', billed({ charges: { restaurant: ['450.00'] }, payments: ['1120.00'] }), { settle_allowed: 'wholeBill' }],
  ['hotel_bill_saved', 'more paid than owed', billed({ payments: ['1200.00'] }), { settle_allowed: 'settleRule' }],
  ['hotel_open_balance', 'paid in full after a promo', billed({ whole_bill_discount: amount('120.00'), payments: ['1000.00'] }), { total_charge: 'afterDiscounts', balance: 'afterDiscounts', check_out_allowed: 'afterDiscounts' }],
  ['hotel_open_balance', 'a restaurant bill not paid', billed({ charges: { restaurant: ['450.00'] }, payments: ['1120.00'] }), { total_charge: 'wholeBill', balance: 'wholeBill', check_out_allowed: 'wholeBill' }],
  ['hotel_open_balance', 'a restaurant bill and a promo', billed({ charges: { restaurant: ['450.00'] }, whole_bill_discount: amount('120.00') }), { total_charge: 'wholeBill+afterDiscounts', balance: 'wholeBill+afterDiscounts' }],
  ['hotel_open_balance', 'more paid than owed', billed({ payments: ['1200.00'] }), { check_out_allowed: 'settleRule' }],

  ['hotel_payment_spread', 'a card above what is owed', spread('1200.00', [line('room_night', '1000.00')], { pay_type: 'credit_card' }), { accepted: 'noMoreThanBill', payment_per_line: 'perBill', paid_so_far_per_line: 'perBill', change: 'noChange', deposit_available: 'noMoreThanBill' }],
  ['hotel_payment_spread', 'a payment of nothing', spread('0.00', [line('room_night', '1000.00')]), { accepted: 'nothingIsNoEntry', payment_per_line: 'perBill', paid_so_far_per_line: 'perBill', change: 'noChange', deposit_available: 'nothingIsNoEntry' }],
  ['hotel_payment_spread', 'a deduction on the bill', spread('1000.00', [line('room_night', '1000.00'), line('other_charge', '-200.00')]), { payment_per_line: 'perBill', paid_so_far_per_line: 'perBill', change: 'changeOfTotal' }],
  ['hotel_payment_spread', 'more used of a deposit than there was', spread('600.00', [line('room_night', '1000.00')], { pay_type: 'from_deposit', deposits: ['500.00'], earlier_payments_from_deposit: ['700.00'] }), { deposit_available: 'depositEnough', payment_per_line: 'perBill', paid_so_far_per_line: 'perBill' }],
  ['hotel_deposit_balance', 'a deposit given back twice', { events: [{ what: 'deposit', amount: '1000.00' }, { what: 'return_deposit' }, { what: 'return_deposit' }] }, { remaining_deposit: 'depositOnce', refund_total: 'depositOnce', each_refund: 'depositOnce' }],
  ['hotel_deposit_balance', 'a payment given back and a deposit given back twice', { events: [{ what: 'deposit', amount: '1000.00' }, { what: 'refund_a_payment', amount: '300.00' }, { what: 'return_deposit' }, { what: 'return_deposit' }] }, { remaining_deposit: 'depositOnce', refund_total: 'depositOnce', each_refund: 'depositOnce' }],
  ['hotel_deposit_balance', 'nothing to give back', { events: [{ what: 'return_deposit' }] }, { each_refund: 'nothingIsNoEntry' }],
  ['hotel_statement_of_account', 'a deposit used and a credit sale', oneAccount([reference('charge_to_account', '3000.00', '1'), reference('from_deposit', '500.00', '2')], []), { credits: 'creditSales', balance: 'creditSales' }],
  ['hotel_statement_of_account', 'only more collected than owed', oneAccount([], [posted('200.00')]), { rows_shown: 'onlyWhatIsOnAccount', debits: 'onlyWhatIsOnAccount', balance: 'onlyWhatIsOnAccount' }],
  ['hotel_statement_of_account', 'two equal collections', oneAccount([reference('charge_to_account', '500.00', '1')], [posted('200.00'), posted('200.00')]), { rows_shown: 'creditSales+rowsOneByOne', debits: 'rowsOneByOne', credits: 'creditSales', balance: 'creditSales+rowsOneByOne' }],
  ['hotel_statement_of_account', 'a payment of nothing', oneAccount([reference('from_deposit', '0.00', '1')], []), { rows_shown: 'creditSales+nothingIsNoEntry' }],
  ['hotel_statement_of_account', 'credit of a booking still open', oneAccount([reference('charge_to_account', '500.00', '1')], [], 'open'), { rows_shown: 'creditSales+openToo', credits: 'creditSales+openToo', balance: 'creditSales+openToo' }],
  ['hotel_registration_card', 'two prices', guestRooms([['2021-04-05', '1500.00'], ['2021-04-06', '1200.00']]), { rooms: 'cardOnePrice' }],
  ['hotel_registration_card', 'an extra bed', guestRooms([['2021-04-05', '1500.00', '350.00']]), { rooms: 'cardExtras', grand_total: 'cardExtras' }],
  ['hotel_event_contract', 'three decimals', contract({ other_charges: [{ quantity: 3, price: '33.335' }] }), { other_charges: 'twoDecimals+rounding', total: 'twoDecimals+rounding', balance: 'twoDecimals+rounding' }],
  ['hotel_event_contract', 'only a guest room', contract({ payments: [{ for: 'room_night', amount: '1500.00', reference_number: '2' }] }), { total: 'contractWhole', paid: 'contractWhole', paid_per_reference: 'contractWhole' }],
  ['hotel_event_contract', 'two payments with one number', contract({ payments: [forHall('100.00', '1'), forHall('200.00', '1')] }), { paid_per_reference: 'paymentsOneByOne' }],
  ['hotel_event_contract', 'a payment of nothing', contract({ payments: [forHall('100.00', '1'), forHall('0.00', '2')] }), { paid_per_reference: 'nothingIsNoEntry' }],

  ['hotel_shift_close', 'only a card payment', closing({ payments: [{ pay_type: 'credit_card', amount: '500.00' }] }), { expected_on_hand: 'cashApart', deficit: 'cashApart' }],
  ['hotel_shift_close', 'only the number of cheques', closing({ number_of_checks: 2 }), { saved_check_total: 'chequeAmount' }],
  ['hotel_daily_cash_report', 'only card slips', oneDay([], [], { card_slips_amount: '300.00' }), { closing_total: 'cashApart', deficit_or_overage: 'cashApart' }],
  ['hotel_daily_cash_report', 'only a number of cheques', oneDay([], [], { number_of_checks: 2 }), { closing_total: 'chequeAmount', deficit_or_overage: 'chequeAmount' }],
  ['hotel_daily_cash_report', 'cheques with their amount', oneDay([], [], { number_of_checks: 2, checks_amount: '700.00' }), { closing_total: 'cashApart+chequeAmount', deficit_or_overage: 'cashApart+chequeAmount' }],
  ['hotel_daily_cash_report', 'only two equal payments', oneDay(twoTowels, twoTowelsPaid), { total_sales: 'salesByDay+equalRows', running_total: 'equalRows', deficit_or_overage: 'equalRows' }],
  ['hotel_daily_cash_report', 'only a charge taken off', oneDay([booked('B1', 'Guest One', {})], [paid('B1', 'GONE', '1000.00', '2021-04-05 09:00', 5)]), { running_total: 'removedToo', deficit_or_overage: 'removedToo' }],
  ['hotel_daily_cash_report', 'only money after midnight', oneDay(inRoom(night('N1', '1', '2021-04-07', '1500.00')), [ofRoom('1500.00', '2021-04-06 01:00')]), { running_total: 'afterMidnight', deficit_or_overage: 'afterMidnight' }],
  ['hotel_daily_cash_report', 'money after midnight and card slips', oneDay(inRoom(night('N1', '1', '2021-04-07', '1500.00')), [ofRoom('1500.00', '2021-04-06 01:00')], { card_slips_amount: '300.00' }), { running_total: 'afterMidnight', closing_total: 'cashApart', deficit_or_overage: 'afterMidnight+cashApart' }],
  ['hotel_cash_summary_report', 'a senior room paid once', days(5, 6, inRoom(seniorRoom('2021-04-05')), [ofRoom('800.00')]), { room_senior_discount: 'vatApart' }],
  ['hotel_cash_summary_report', 'a senior room of another day', days(5, 6, inRoom(seniorRoom('2021-04-09')), [ofRoom('800.00')]), { room_senior_discount: 'discountByNight+vatApart' }],
  ['hotel_cash_summary_report', 'a senior room paid twice', days(5, 6, inRoom(seniorRoom('2021-04-05')), [ofRoom('500.00'), ofRoom('300.00')]), { room_senior_discount: 'oncePerNight+vatApart' }],
  ['hotel_cash_summary_report', 'a promo paid twice', days(5, 6, inRoom(promoRoom('2021-04-05')), [ofRoom('500.00'), ofRoom('508.00')]), { room_general_discount: 'oncePerNight' }],
  ['hotel_cash_summary_report', 'a promo of another day', days(5, 6, inRoom(promoRoom('2021-04-09')), [ofRoom('1008.00')]), { room_general_discount: 'discountByNight' }],
  ['hotel_cash_summary_report', 'only money on account', days(5, 6, [], [], { account_collections: [{ shift: 5, amount: '400.00' }] }), { total_cash: 'accountsToo' }],
  ['hotel_cash_summary_report', 'only a charge taken off', days(5, 6, [booked('B1', 'Guest One', {})], [paid('B1', 'GONE', '100.00', '2021-04-05 09:00', 5)]), { total_cash: 'removedToo' }],
  ['hotel_cash_summary_report', 'only two equal charges', days(5, 6, [booked('B1', 'Guest One', { other_charges: ['O1', 'O2'].map((id) => ({ line: id, total: '150.00' })) })], ['O1', 'O2'].map((id) => paid('B1', id, '150.00', '2021-04-05 09:00', 5))), { total_cash: 'equalRows' }],
  ['hotel_cash_summary_report', 'only a counted difference', summary([shift(5, '2021-04-05', {}, {}, { overage: '20.00' })], [], []), { total_cash: 'countNotMoney', overage: 'countedAgain' }],
  ['hotel_accounting_entries_report', 'the cash the drawer started with', summary([shift(5, '2021-04-05', { 1000: 2 }, { 1000: 2 })], [], []), { cash_on_hand: 'cashReceived' }],
  ['hotel_accounting_entries_report', 'a shift number that was never used', summary([shift(5, '2021-04-05', {}, { 1000: 1 }), shift(7, '2021-04-07', {}, {})], inRoom(room()), [ofRoom('1000.00')]), { cash_on_hand: 'missingShift' }],
  ['hotel_accounting_entries_report', 'a senior room paid in full', summary([shift(5, '2021-04-05', {}, { 500: 1, 100: 3 })], inRoom(seniorRoom('2021-04-05')), [ofRoom('800.00')]), { senior_discount: 'vatApart', output_vat: 'vatOfSenior' }],
  ['hotel_accounting_entries_report', 'a senior room paid in part', summary([shift(5, '2021-04-05', {}, { 500: 1 })], inRoom(seniorRoom('2021-04-05', { amount_paid_so_far: '500.00' })), [ofRoom('500.00')]), { senior_discount: 'discountNotPaid+vatApart', output_vat: 'vatOfSenior' }],
  ['hotel_accounting_entries_report', 'a senior room of another day', summary([shift(5, '2021-04-05', {}, { 500: 1, 100: 3 })], inRoom(seniorRoom('2021-04-09')), [ofRoom('800.00')]), { senior_discount: 'discountByNight+vatApart', room_revenue: 'incomeByCharge', output_vat: 'incomeByCharge+vatOfSenior' }],
  ['hotel_accounting_entries_report', 'a deduction from a senior', lessForSenior('-96.00'), { cash_on_hand: 'cashReceived', senior_discount: 'vatApart', deficit: 'countedAgain', function_revenue: 'incomeByCharge+vatOfDeduction', output_vat: 'vatOfSenior' }],
  ['hotel_accounting_entries_report', 'an exact half centavo', oneHall('1500.38'), { cash_on_hand: 'cashReceived', function_revenue: 'halfCentavo', output_vat: 'halfCentavo' }],
  ['hotel_accounting_entries_report', 'two charges with a part of a centavo each', oneHall('100.00', '100.00'), { cash_on_hand: 'cashReceived', function_revenue: 'taxEach', output_vat: 'taxEach' }],
  ['hotel_accounting_entries_report', 'only an item', oneDayBooks([booked('B1', 'Guest One', { amenities: [item('A1', 'Towel', '112.00', 1, '112.00')] })], [paid('B1', 'A1', '112.00', '2021-04-05 09:00', 5)]), { cash_on_hand: 'cashReceived', room_revenue: 'itemsApart', function_revenue: 'itemsApart' }],
  ['hotel_accounting_entries_report', 'a room at a lower price', oneDayBooks(inRoom(promoRoom('2021-04-05')), [ofRoom('1008.00')]), { cash_on_hand: 'cashReceived', room_revenue: 'priceAgreed', output_vat: 'priceAgreed' }],
  ['hotel_accounting_entries_report', 'an extra bed', oneDayBooks(inRoom(room({ extras: '336.00', amount_paid_so_far: '1456.00' })), [ofRoom('1456.00')]), { cash_on_hand: 'cashReceived', room_revenue: 'extraBedsToo', output_vat: 'extraBedsToo' }],
  ['hotel_accounting_entries_report', 'only a deposit', oneDayBooks([], [], { deposits: [{ shift: 5, amount: '1120.00' }] }), { cash_on_hand: 'cashReceived', room_revenue: 'incomeByCharge', output_vat: 'incomeByCharge' }],
  ['hotel_accounting_entries_report', 'a deposit and a room at a lower price', oneDayBooks(inRoom(promoRoom('2021-04-05')), [ofRoom('1008.00')], { deposits: [{ shift: 5, amount: '1120.00' }] }), { cash_on_hand: 'cashReceived', room_revenue: 'incomeByCharge+priceAgreed', output_vat: 'incomeByCharge+priceAgreed' }],

  ['hotel_room_revenue_report', 'a stay that began before', { from_date: '2021-04-10', to_date: '2021-04-29', bookings: [left('B1', '2021-04-11 11:00', [['1', '1500.00'], ['1', '1500.00']])] }, { rooms: 'revenueByNight', total_revenue: 'revenueByNight' }],
  ['hotel_room_revenue_report', 'a guest who still owes', april15({ status: 'checked_out_not_settled' }), { rooms: 'unsettledToo', total_revenue: 'unsettledToo' }],
  ['hotel_room_revenue_report', 'the end of a month', april([], '2021-04-30'), { rooms: 'monthEnd', total_revenue: 'monthEnd' }],
  ['hotel_sales_by_transaction_report', 'only two payments', april15({ total_paid: '1120.00', vat: '120.00', number_of_payments: 2 }), { rows: 'daysAreNights' }],
  ['hotel_sales_by_transaction_report', 'only another VAT', april15({ total_paid: '1120.00', vat: '100.00' }), { rows: 'vatOfSale', total_vat: 'vatOfSale' }],
  ['hotel_sales_by_transaction_report', 'a guest who still owes', april15({ total_paid: '1000.00', vat: '120.00', status: 'checked_out_not_settled' }), { rows: 'unsettledToo', total_paid: 'unsettledToo', total_vat: 'unsettledToo' }],
  ['hotel_sales_by_transaction_report', 'a guest who left at midnight', april([left('B1', '2021-04-30 00:00', [['1', '1120.00']], { total_paid: '1120.00', vat: '120.00' })]), { rows: 'midnightTwice', total_paid: 'midnightTwice', total_vat: 'midnightTwice' }],
  ['hotel_sales_by_transaction_report', 'nothing paid', april15({ vat: '120.00', number_of_payments: 0 }), { rows: 'everyBooking', total_vat: 'everyBooking' }],
  ['hotel_sales_by_transaction_report', 'more paid than the rooms cost', april15({ total_paid: '1500.00', vat: '160.71' }), { rows: 'chargesMissing', total_vat: 'chargesMissing' }],
  ['hotel_sales_by_transaction_report', 'a senior discount', april15({ total_paid: '1020.00', vat: '120.00', senior_pwd_discount: '100.00' }), { rows: 'seniorsMissing', total_vat: 'seniorsMissing', total_senior_pwd_discount: 'seniorsMissing' }],
  ['hotel_sales_by_transaction_report', 'a discount above the rooms', april15({ total_paid: '3000.00', vat: '321.43', discount: '1500.00' }), { rows: 'chargesMissing', total_vat: 'chargesMissing', total_discount: 'chargesMissing' }],
  ['hotel_sales_by_transaction_report', 'a guest who still owes and paid for more than the rooms', april15({ total_paid: '1500.00', vat: '160.71', status: 'checked_out_not_settled' }), { rows: 'chargesMissing+unsettledToo', total_paid: 'unsettledToo', total_vat: 'chargesMissing' }],
];

// These stand for a whole report that the suite does not have, or works out in a way of its own, so nothing else shares their field.
const ALONE = ['perBill', 'salesByDay', 'countedAgain', 'slipsReceived', 'promoInPrice', 'entryBalances', 'creditOfDay', 'accountApart', 'creditOneByOne', 'noChange', 'noShift', 'notTaken'];

for (const [calc, facts, input, wanted] of WHY) {
  test(`${calc}: the reason with ${facts}`, async () => {
    const { reasons } = await HOTEL[calc](freeze(input));
    const others = Object.entries(reasons).filter(([field, id]) => !wanted[field] && ALONE.includes(id));
    assert.deepEqual(reasons, { ...wanted, ...Object.fromEntries(others) });
  });
}

test('Every cause has a case that gives it and a case that differs for another cause', async () => {
  assert.equal(WHY.length, 104);
  const given = new Map();
  for (const [calc, , , wanted] of WHY) for (const [field, id] of Object.entries(wanted)) given.set(`${calc}.${field}`, [...(given.get(`${calc}.${field}`) ?? []), id.split('+')]);
  const all = [...given.values()];
  const causes = Object.keys(HOTEL_REASONS).filter((id) => !id.includes('+') && !ALONE.includes(id));
  assert.equal(causes.length, 64);
  const isTold = (id) => all.some((ids) => ids.some((one) => one.includes(id)) && ids.some((one) => !one.includes(id)));
  assert.deepEqual(causes.filter((id) => !isTold(id)), []);
});

/** Reasons for a field with no figure in the suite, or, for the totals of an entry, for what its lines and the accounts without a line add up to. */
const NOT_ADDED_UP = ['perBill', 'promoInPrice', 'noShift', 'notTaken', 'entryBalances'];
const isFigure = (value) => typeof value === 'string' && /^-?\d+\.\d\d$/.test(value);
const areFigures = (value) => Array.isArray(value) && value.every(isFigure);

test('The causes that are named make up the whole difference, and rounding is told where a part comes from it', async () => {
  const facts = [...Object.entries(CASES).flatMap(([calc, cases]) => cases.map((one) => [calc, one[1]])), ...WHY.map(([calc, , input]) => [calc, input])];
  assert.equal(facts.length, 240);
  const checked = { named: 0, figures: 0, rounded: 0 };
  for (const [calc, input] of facts) {
    const { earlier, suite, reasons } = await HOTEL[calc](input);
    for (const [field, id] of Object.entries(reasons)) {
      const [faults, model] = CAUSES[calc]?.[field] ?? [];
      if (NOT_ADDED_UP.includes(id) || calc === 'hotel_payment_spread') continue;
      const more = moreFacts[calc]?.(input);
      const figureWith = (ids) => model(input, (one) => ids.includes(one), more);
      const named = id.split('+');
      assert.equal(asText(figureWith(named)), asText(figureWith(faults)), `${calc}.${field}: ${id}`);
      if (hasRounding(figureWith, named)) {
        assert.match(HOTEL_REASONS[id].text, /round/, `${calc}.${field}: ${id}`);
        checked.rounded += 1;
      }
      checked.named += 1;
      if (areFigures(earlier[field]) && areFigures(suite[field])) assert.deepEqual([asText(figureWith(named)), asText(figureWith([]))], [asText(earlier[field]), asText(suite[field])], `${calc}.${field}: ${id}`);
      if (!isFigure(earlier[field]) || !isFigure(suite[field])) continue;
      assert.equal(figureWith(named).sub(figureWith([])).toFixed(2), dec(earlier[field]).sub(suite[field]).toFixed(2), `${calc}.${field}: ${id}`);
      checked.figures += 1;
    }
  }
  assert.deepEqual(checked, { named: 457, figures: 374, rounded: 73 });
});

test('The largest cause is told first', async () => {
  // The discount left out is 120.00 and the restaurant 450.00, then the other way round.
  const facts = (meal, less) => billed({ charges: { restaurant: [meal] }, whole_bill_discount: amount(less) });
  assert.equal((await HOTEL.hotel_open_balance(facts('450.00', '120.00'))).reasons.balance, 'wholeBill+afterDiscounts');
  assert.equal((await HOTEL.hotel_open_balance(facts('120.00', '450.00'))).reasons.balance, 'afterDiscounts+wholeBill');
});

test('No cause is left out, however many there are', async () => {
  // One of three guests is a senior. There are a hall, a deduction, an amount off with a percent left beside it, and parts of a centavo.
  const { reasons } = await HOTEL.hotel_bill_saved(billed({
    rooms: ['1000.33', '900.33'], charges: { function_rooms: ['5000.00'], other_charges: ['-200.00'] }, senior_or_pwd_ids: 1, guests: 3, whole_bill_discount: off('amount', '10.00', '333.33'),
  }));
  assert.deepEqual(reasons.folio_balance.split('+').sort(), ['afterDiscounts', 'better', 'discountKind', 'lawCovers', 'notOnDeduction', 'perCharge', 'vatOut']);
});

test('The owner of the small hotel approves what the rules want approved', async () => {
  const desk = await Desk.open();
  await desk.openShift();
  const { booking } = await desk.book([]);
  await desk.deposit(booking, '100.00');
  await desk.do('returnDeposit', { booking });
  await desk.charge(booking, { price: '50.00' });
  const { payment } = await desk.pay(booking, '50.00');
  await desk.do('refundPayment', { payment, reason: 'Sample' });
  const approvals = await desk.store.list('approval');
  const staff = await desk.store.list('staff');
  assert.deepEqual(approvals.map((one) => one.data.Action).sort(), ['DepositReturn', 'Refund']);
  assert.deepEqual(approvals.map((one) => one.data.ApprovedBy), [staff[0].id, staff[0].id]);
  assert.equal(staff[0].data.UserId, desk.ctx.user.id);
});

test('The entry of the books balances where the earlier one did not', async () => {
  const { suite } = await HOTEL.hotel_accounting_entries_report(booksDay);
  assert.equal(suite.total_debit, suite.total_credit);
});

test('The same facts give the same answer again', async () => {
  const first = await HOTEL.hotel_daily_cash_report(longDay('2021-04-05'));
  await HOTEL.hotel_bill_saved(billed());
  assert.deepEqual(await HOTEL.hotel_daily_cash_report(longDay('2021-04-05')), first);
});

const isCombined = (id) => id.includes('+');

test('Every reason is one plain sentence or two, and says which figure to trust', () => {
  const reasons = Object.entries(HOTEL_REASONS).filter(([id]) => !isCombined(id));
  assert.equal(reasons.length, 76);
  for (const [id, { text, right }] of reasons) {
    assert.ok(['suite', 'earlier', 'ask'].includes(right), id);
    assert.match(text, /^[A-Z][^\u2000-\uffff]{30,220}\.$/, id);
  }
});

test('Causes that add up are both told, and one that has to be asked is asked', () => {
  const combined = Object.keys(HOTEL_REASONS).filter(isCombined);
  assert.equal(combined.length, 2698);
  for (const id of combined) {
    const parts = id.split('+').map((one) => HOTEL_REASONS[one]);
    assert.ok(parts.length > 1 && parts.every((part) => HOTEL_REASONS[id].text.includes(part.text)), id);
    assert.equal(HOTEL_REASONS[id].right, parts.some((part) => part.right === 'ask') ? 'ask' : 'suite', id);
  }
});

test('No other list takes the id of a reason of the hotel', () => {
  const ids = Object.keys(HOTEL_REASONS);
  assert.ok(ids.length > 2000);
  assert.deepEqual(ids.filter((id) => REASONS[id].text !== HOTEL_REASONS[id].text), []);
});

test('A price below zero cannot be entered, so there is no figure and a reason says why', async () => {
  const answer = await HOTEL.hotel_package_total({ packages: [{ price: '-5.00', extra_guests: 0, price_per_extra_guest: '0.00' }] });
  assert.deepEqual(answer.suite, { package_totals: null, packages_total: null });
  assert.deepEqual(answer.reasons, { package_totals: 'notTaken', packages_total: 'notTaken' });
});

test('A deposit below zero is left out, and that is the reason', async () => {
  const { suite, reasons } = await HOTEL.hotel_deposit_balance({ events: [{ what: 'deposit', amount: '500.00' }, { what: 'deposit', amount: '-150.00' }] });
  assert.equal(suite.deposit, '500.00');
  assert.equal(reasons.deposit, 'notTaken');
});

/** The same code with another earlier method behind it: every amount is off and every yes or no is something else. */
async function withAlteredEarlierMethod() {
  const change = (source) => source.replace("const money = (value) => num(value)", "const money = (value) => num(value).add('7.77')").replace("(value ? 'yes' : 'no')", "(value ? 'no' : 'yes')").replaceAll(/accepted: '(yes|no)'/g, "accepted: 'unknown'");
  const hooks = registerHooks({
    resolve(name, context, next) {
      const found = next(name, context);
      return context.parentURL?.endsWith('?altered') && found.url.includes('/web/compare/') ? { ...found, url: `${found.url}?altered` } : found;
    },
    load(url, context, next) {
      const found = next(url, context);
      return url.endsWith('/earlier/hotel.mjs?altered') ? { ...found, source: change(String(found.source)) } : found;
    },
  });
  try {
    return (await import('../web/compare/explain/hotel.mjs?altered')).HOTEL;
  } finally {
    hooks.deregister();
  }
}

test('Changing the earlier method changes no figure of the suite', async () => {
  const altered = await withAlteredEarlierMethod();
  const facts = Object.entries(CASES).flatMap(([calc, cases]) => cases.map((one) => [calc, one[1]]));
  assert.equal(facts.length, Object.values(COUNTS).reduce((sum, one) => sum + one, 0));
  const moved = new Set();
  for (const [calc, input] of facts) {
    const [now, then] = [await HOTEL[calc](input), await altered[calc](input)];
    assert.deepEqual(then.suite, now.suite, calc);
    if (JSON.stringify(then.earlier) !== JSON.stringify(now.earlier)) moved.add(calc);
  }
  assert.equal(moved.size, 22);
});
