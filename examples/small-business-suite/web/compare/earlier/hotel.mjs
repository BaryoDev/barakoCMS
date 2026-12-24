// The earlier way of working out hotel figures, restated from its written rules with its faults left in.
// Nothing here is used for a figure of the suite.
import { dec } from '../../engine/decimal.mjs';
import { netInBinary, seniorInBinary } from './hotel-rounding.mjs';

const ZERO = dec(0);
const NO_ROWS = [];
const num = (value) => (value === null || value === undefined || value === '' ? ZERO : dec(value));
const add = (values) => values.reduce((total, value) => total.add(num(value)), ZERO);
const money = (value) => num(value).toFixed(2);
const count = (value) => num(value).toFixed(0);
const orUsual = (value, usual) => (value === null || value === undefined || value === '' ? usual : value);
const yes = (value) => (value ? 'yes' : 'no');

/** Storage keeps two decimals and cuts the rest off, toward zero. */
function cut(value) {
  const cents = num(value).abs().mul(100).floor().div(100);
  return num(value).cmp(0) < 0 ? cents.neg() : cents;
}

const uniqueBy = (rows, keyOf) => [...new Map(rows.map((row) => [JSON.stringify(keyOf(row)), row])).values()];
const same = (value) => num(value).toFixed(2);

// ---- Rooms, items and packages

/** Extra breakfasts are held to the number of extra beds. */
const breakfastsOf = (night) => num(night.extra_breakfasts).min(num(night.extra_beds));
const extrasOf = (night) => num(night.extra_beds).mul(num(night.extra_bed_price)).add(breakfastsOf(night).mul(num(night.extra_breakfast_price)));

export function roomNights({ nights }) {
  const totals = nights.map((night) => num(night.rate_charged).add(extrasOf(night)));
  return { night_totals: totals.map(money), breakfasts_charged: nights.map((night) => count(breakfastsOf(night))), rooms_total: money(add(totals)) };
}

/** The rates here are fixed at 12 and 20 percent, whatever the settings say. */
const seniorRate = (rate) => num(rate).mul('0.80').div('1.12').round(2);

export function roomSeniorRate({ nights }) {
  const rates = nights.map((night) => (night.senior_or_pwd && !night.general_discount_already ? seniorRate(night.rate) : num(night.rate)));
  const totals = nights.map((night, i) => rates[i].add(extrasOf(night)));
  return { rate_after_discount: rates.map(money), night_totals: totals.map(money), rooms_total: money(add(totals)) };
}

/** Percent of the starting price first, then the amount. There is no floor at zero. */
function lessDiscount(price, { kind, percent, amount } = {}) {
  if (!kind || kind === 'none') return price;
  const share = kind === 'amount' ? ZERO : price.mul(num(percent)).div(100);
  return price.sub(share).sub(kind === 'percent' ? ZERO : num(amount)).round(2);
}

export function roomGeneralDiscount(input) {
  const rate = num(input.rate);
  const after = input.senior_discount_already ? rate : lessDiscount(rate, input.discount);
  return { rate_after_discount: money(after), discount_given: money(rate.sub(after)), night_total: money(after.add(extrasOf(input))) };
}

export function amenityDiscount({ unit_price, quantity, discounts_in_order }) {
  const price = discounts_in_order.reduce(lessDiscount, num(unit_price));
  return { price_after_discount: money(price), line_total: money(price.mul(num(quantity))) };
}

const packageTotal = (pack) => num(pack.price).add(num(pack.extra_guests).mul(num(pack.price_per_extra_guest)));

export function packageTotals({ packages }) {
  const totals = packages.map(packageTotal);
  return { package_totals: totals.map(money), packages_total: money(add(totals)) };
}

const otherTotal = (charge) => cut(num(charge.quantity).mul(num(charge.price)));

export function otherCharges({ charges }) {
  const totals = charges.map(otherTotal);
  return { charge_totals: totals.map(money), charges_total: money(add(totals)) };
}

// ---- The bill

const KINDS = ['rooms', 'amenities', 'other_charges', 'function_rooms', 'packages', 'restaurant'];
const chargesOf = (charges, kinds) => add(kinds.flatMap((kind) => charges[kind] ?? []));
/** The list of open bookings does not know the restaurant. */
const listTotal = (charges) => chargesOf(charges, KINDS.filter((kind) => kind !== 'restaurant'));

/** The kind of the discount is not looked at, so a percent and an amount are both taken. Not rounded. */
const wholeBillDiscount = (total, discount) => num(discount?.percent).mul(total).div(100).add(num(discount?.amount));

/** VAT stays in the bill. */
const wholeBillSenior = (base, guests, { senior_or_pwd_ids, vat_rate, senior_pwd_rate }) => (
  seniorInBinary(base.div(num(orUsual(vat_rate, '0.12')).add(1)), num(senior_or_pwd_ids).toNumber(), guests.toNumber(), num(orUsual(senior_pwd_rate, '0.20')).toNumber())
);

/** The booking screen does not take the general discount off first. Null when it fails: on a booking just made, and on a guest count of zero. */
function seniorOnScreen(total, input) {
  const guests = num(input.guests);
  if (!input.booking_already_saved) return null;
  if (guests.isZero()) return num(input.senior_or_pwd_ids).isZero() ? ZERO : null;
  return wholeBillSenior(total, guests, input);
}

export function billScreen(input) {
  const total = chargesOf(input.charges, KINDS);
  const paid = add(input.payments);
  const discount = wholeBillDiscount(total, input.whole_bill_discount);
  const senior = seniorOnScreen(total, input);
  // When the senior part cannot be worked out, the fallback takes the general discount off a second time.
  const balance = total.sub(paid).sub(discount).sub(senior ?? discount);
  return { total_charges: money(total), total_paid: money(paid), discount: money(discount), senior_pwd_discount: money(senior), balance: money(balance) };
}

/** The figures that are worked out once more when the window closes start from the discount as it was stored. */
export function billSaved(input) {
  const total = chargesOf(input.charges, KINDS);
  const paid = add(input.payments);
  const discount = cut(wholeBillDiscount(total, input.whole_bill_discount));
  const base = total.sub(discount);
  const guests = num(input.guests);
  const senior = wholeBillSenior(base, guests.cmp(0) > 0 ? guests : dec(1), input);
  return {
    total_charges: money(total), discount: money(discount), vat: money(base.sub(base.div(num(orUsual(input.vat_rate, '0.12')).add(1))).round(2)),
    senior_pwd_discount: money(senior), final_charge: money(base.sub(senior)), total_paid: money(paid),
    folio_balance: money(total.sub(senior).sub(paid)), settle_allowed: yes(listTotal(input.charges).cmp(paid) <= 0),
  };
}

export function openBalance({ charges, payments }) {
  const [total, paid] = [listTotal(charges), add(payments)];
  return { total_charge: money(total), amount_paid: money(paid), balance: money(total.sub(paid)), check_out_allowed: yes(total.cmp(paid) <= 0) };
}

export function agentShare({ total_charges, agent_percent, agent_amount }) {
  const share = num(total_charges).mul(num(agent_percent)).div(100).add(num(agent_amount));
  return { share_on_screen: money(share), share_saved: money(cut(share)) };
}

// ---- Payments, deposits and accounts

const PAID_FIRST = ['room_night', 'amenity', 'other_charge', 'function_room', 'package'];

export function paymentSpread({ amount_paid, pay_type, lines, deposits, earlier_payments_from_deposit }) {
  const unpaid = lines.map((line) => num(line.total).sub(num(line.already_paid)));
  const amount_needed = money(add(unpaid));
  const held = add(deposits).sub(add(earlier_payments_from_deposit));
  if (pay_type === 'from_deposit' && held.cmp(num(amount_paid)) < 0) return { accepted: 'no', amount_needed, deposit_available: money(held) };

  if (num(amount_paid).cmp(0) <= 0) {
    return { accepted: 'yes', amount_needed, payment_per_line: lines.map(() => 'blank'), paid_so_far_per_line: lines.map((line) => money(line.already_paid)), change: 'blank' };
  }
  let left = num(amount_paid);
  const given = lines.map(() => null);
  const order = lines.map((line, i) => i).sort((a, b) => PAID_FIRST.indexOf(lines[a].kind) - PAID_FIRST.indexOf(lines[b].kind) || a - b);
  for (const i of order) {
    // A deduction is skipped, so it never lowers what the other lines take. A line reached after the money has run out still gets a payment, of nothing.
    if (unpaid[i].cmp(0) <= 0) continue;
    given[i] = left.min(unpaid[i]);
    left = left.sub(given[i]);
  }
  return {
    accepted: 'yes', amount_needed, payment_per_line: given.map((part) => (part ? money(part) : 'blank')),
    paid_so_far_per_line: lines.map((line, i) => money(num(line.already_paid).add(num(given[i])))), change: money(left),
  };
}

export function depositBalance({ events }) {
  let [taken, used, returned] = [ZERO, ZERO, ZERO];
  const refunds = [];
  // What was given back before is not taken off here, so a deposit can be returned again and again.
  const unused = () => taken.sub(used);
  for (const { what, amount } of events) {
    if (what === 'deposit') taken = taken.add(num(amount));
    if (what === 'payment_from_deposit' && num(amount).cmp(unused()) <= 0) used = used.add(num(amount));
    if (what === 'refund_a_payment') refunds.push(num(amount));
    if (what === 'return_deposit') {
      refunds.push(unused());
      returned = returned.add(unused());
    }
  }
  return { deposit: money(taken), remaining_deposit: money(unused().sub(returned)), refund_total: money(add(refunds)), each_refund: refunds.map(money) };
}

export function guestReceivable({ payments, collections }) {
  return { balance: money(add(collections).sub(paidBy(payments, 'charge_to_account')).round(2)) };
}

const paidBy = (payments, type) => add(payments.filter((p) => p.pay_type === type).map((p) => p.amount));

/** The payments from a deposit are taken for the credit sales, and rows that look the same are printed once. */
export function statementOfAccount({ bookings, collections }) {
  const credits = uniqueBy(bookings.filter((b) => b.status === 'settled').flatMap((b) => b.payments.filter((p) => p.pay_type === 'from_deposit').map((p) => ({ ...p, booking: b.booking, left: b.checked_out }))),
    (p) => [p.booking, p.left, same(p.amount), p.reference_code ?? '', p.reference_number ?? '']);
  const debits = uniqueBy(collections, (c) => [c.posted_at, same(c.amount), c.explanation ?? '', c.bank ?? '', c.check_number ?? '']);
  const [debit, credit] = [debits, credits].map((rows) => add(rows.map((row) => row.amount)));
  return { rows_shown: count(debits.length + credits.length), debits: money(debit), credits: money(credit), balance: money(debit.sub(credit)) };
}

// ---- Printed papers

const nextDay = (day) => new Date(Date.parse(`${day}T00:00:00Z`) + 86400000).toISOString().slice(0, 10);
const byKey = (rows, keyOf) => rows.reduce((groups, row) => groups.set(keyOf(row), [...(groups.get(keyOf(row)) ?? []), row]), new Map());

const groupedBy = (rows, keyOf) => [...byKey(rows, (row) => JSON.stringify(keyOf(row))).values()];

export function registrationCard({ nights }) {
  const rooms = [...byKey(nights, (n) => n.room)].map(([room, own]) => {
    const days = own.map((n) => n.date).sort();
    const rate = own.map((n) => num(n.rate_charged)).reduce((most, one) => most.max(one));
    return { room, from: days[0], to: nextDay(days.at(-1)), nights: count(own.length), rate: money(rate), total: money(add(own.map((n) => n.rate_charged))) };
  });
  return { rooms, grand_total: money(add(rooms.map((r) => r.total))) };
}

export function eventContract(input) {
  const [packages, halls, others] = [add(input.packages.map(packageTotal)), add(input.function_rooms.map((f) => f.total)), add(input.other_charges.map(otherTotal))];
  const total = packages.add(halls).add(others);
  const counted = input.payments.filter((p) => ['package', 'function_room', 'other_charge'].includes(p.for));
  const paid = add(counted.map((p) => p.amount));
  return {
    packages: money(packages), function_rooms: money(halls), other_charges: money(others), total: money(total), paid: money(paid), balance: money(total.sub(paid)),
    paid_per_reference: [...byKey(counted, (p) => p.reference_number ?? 'NA')].map(([reference_number, rows]) => ({ reference_number, amount: money(add(rows.map((p) => p.amount))) })),
  };
}

// ---- Shifts

const pieces = (counts) => add(Object.entries(counts ?? {}).map(([value, many]) => num(value).mul(num(many))));
const NOT_IN_DRAWER = ['charge_to_account', 'from_deposit'];

export function shiftClose(input) {
  const beginning = pieces(input.opening_counts);
  const received = add(input.payments.filter((p) => !NOT_IN_DRAWER.includes(p.pay_type)).map((p) => p.amount));
  const [deposits, refunds] = [add(input.deposits), add(input.refunds)];
  const collected = add(input.account_collections);
  const expected = beginning.add(received).add(collected).add(deposits).sub(refunds);
  const actual = pieces(input.closing_counts).add(num(input.card_slips_amount)).add(num(input.checks_amount));
  return {
    beginning: money(beginning), payments_received: money(received.add(collected)), deposits: money(deposits), refunds: money(refunds), expected_on_hand: money(expected),
    actual_count: money(actual), overage: money(actual.sub(expected).max(0)), deficit: money(expected.sub(actual).max(0)),
    saved_card_total: money(input.card_slips_amount),
    // The box with the number of cheques is stored in place of their amount.
    saved_check_total: money(input.number_of_checks),
  };
}

const SECTIONS = { rooms: ['room_nights'], function_rooms: ['function_rooms'], amenities: ['amenities'], packages: ['packages', 'other_charges'] };
const TYPES = ['cash', 'credit_card', 'check', 'charge_to_account', 'from_deposit'];

/** Every payment of a section with its line and guest. A payment on a line that was removed is in no section. */
function paidOn(section, { bookings, payments }) {
  const known = new Map(bookings.flatMap((b) => SECTIONS[section].flatMap((list) => (b[list] ?? NO_ROWS).map((line) => [line.line, { line, booking: b }]))));
  return payments.filter((p) => known.has(p.for_line)).map((p) => ({ ...p, ...known.get(p.for_line) }));
}

const amounts = (rows) => add(rows.map((row) => row.amount));
const dayOf = (text) => String(text).slice(0, 10);

/** Against the day of the night: paid before it, on it, or after it. */
const columnOf = ({ line, paid_at }) => (line.date > dayOf(paid_at) ? 'advance' : line.date === dayOf(paid_at) ? 'amount' : 'late');
const inColumn = (rows, column) => rows.filter((row) => columnOf(row) === column);

function packageRows(input, inShift) {
  const paidHere = new Set(input.payments.filter(inShift).map((p) => p.booking));
  const on = (line, wanted) => amounts(input.payments.filter((p) => p.for_line === line.line && wanted(p)));
  const rows = input.bookings.filter((b) => paidHere.has(b.booking)).flatMap((b) => SECTIONS.packages.flatMap((list) => b[list] ?? NO_ROWS).map((line) => ({
    guest: b.guest, total: num(line.total), outside: on(line, (p) => !inShift(p)), inside: on(line, inShift),
  })));
  // Lines of one guest that look the same are taken for one, and what is left is added up for each name.
  const shown = uniqueBy(rows, (r) => [r.guest, same(r.total), same(r.outside), same(r.inside)]);
  return [...byKey(shown, (r) => r.guest)].map(([guest, own]) => {
    const [total, outside, inside] = ['total', 'outside', 'inside'].map((name) => add(own.map((r) => r[name])));
    return { guest, total_price: money(total), paid_outside_shift: money(outside), paid_in_shift: money(inside), balance: money(total.sub(outside).sub(inside)) };
  });
}

export function dailyCashReport(input) {
  const { shift, report_printed_on: printed } = input;
  const inShift = (p) => p.shift === shift.id;
  const own = { bookings: input.bookings, payments: input.payments.filter(inShift) };
  const rooms = paidOn('rooms', own);
  const shown = uniqueBy(rooms.filter((r) => r.line.date <= printed), (r) => [r.line.room, r.line.date, same(r.line.rate_charged), r.booking.guest, dayOf(r.paid_at), same(r.amount)]);
  // Only money dated on the opening day counts as paid ahead, so what comes in after midnight for a later night is left out.
  const ahead = amounts(rooms.filter((r) => columnOf(r) === 'advance' && dayOf(r.paid_at) === shift.date));
  const [advance, amount, late] = ['advance', 'amount', 'late'].map((column) => amounts(inColumn(shown, column)));
  const amenities = amounts(uniqueBy(paidOn('amenities', own), (r) => [r.line.item, same(r.line.price_after_discount), same(r.amount)]));
  const halls = paidOn('function_rooms', own);
  const [hallAdvance, hallAmount, hallLate] = ['advance', 'amount', 'late'].map((column) => amounts(inColumn(halls, column)));
  const packs = packageRows(input, inShift);
  const packsPaid = add(packs.map((r) => r.paid_in_shift));
  const guests = new Map(input.bookings.map((b) => [b.booking, b.guest]));
  const credit = own.payments.filter((p) => p.pay_type === 'charge_to_account');
  const [creditTotal, byDeposit] = [amounts(credit), paidBy(own.payments, 'from_deposit')];
  const [initial, deposits, refunds, collections] = [pieces(shift.opening_counts), add(input.deposits), add(input.refunds), add(input.account_collections)];

  const withoutAdvance = amount.add(late).add(amenities).add(hallAdvance).add(hallAmount).add(hallLate).add(packsPaid);
  const running = initial.add(ahead).add(withoutAdvance).add(deposits).add(collections).sub(creditTotal).sub(byDeposit).sub(refunds);
  const closing = pieces(shift.closing_counts).add(num(shift.card_slips_amount)).add(num(shift.number_of_checks));
  return {
    room_advance_column: money(advance), room_amount_column: money(amount), room_late_column: money(late), room_table_total: money(amount.add(late)), amenity_total: money(amenities),
    function_advance: money(hallAdvance), function_amount: money(hallAmount), function_late: money(hallLate),
    function_rows: groupedBy(halls, (r) => [r.line.room, r.booking.guest]).map((rows) => ({
      room: rows[0].line.room, guest: rows[0].booking.guest, rate: money(rows.map((r) => num(r.line.total)).reduce((most, one) => most.max(one))),
      ...Object.fromEntries(['advance', 'amount', 'late'].map((column) => [column, money(amounts(inColumn(rows, column)))])),
    })),
    package_rows: packs, package_paid_in_shift: money(packsPaid),
    credit_rows: groupedBy(credit, (p) => guests.get(p.booking) ?? '').map((rows) => ({ guest: guests.get(rows[0].booking) ?? '', amount: money(amounts(rows)) })), credit_total: money(creditTotal), by_deposit_total: money(byDeposit),
    initial_cash: money(initial), total_sales: money(withoutAdvance.add(advance)), advance_payments: money(ahead), deposits: money(deposits), refunds: money(refunds), account_collections: money(collections),
    running_total: money(running), closing_total: money(closing), deficit_or_overage: money(running.sub(closing)),
  };
}

/** Everything between the lowest and the highest shift, whether chosen or not. */
function inRange({ from_shift, to_shift }) {
  const [low, high] = [Math.min(from_shift, to_shift), Math.max(from_shift, to_shift)];
  return { low, high, has: (id) => id >= low && id <= high };
}

export function cashSummaryReport(input) {
  const range = inRange(input);
  const own = { bookings: input.bookings, payments: input.payments.filter((p) => range.has(p.shift)) };
  const shifts = input.shifts.filter((s) => range.has(s.id));
  const ofShifts = (rows) => amounts(rows.filter((row) => range.has(row.shift)));
  const sections = {
    rooms: paidOn('rooms', own), function_rooms: paidOn('function_rooms', own), amenities: paidOn('amenities', own),
    packages: uniqueBy(paidOn('packages', own), (r) => [r.booking.guest, r.pay_type, same(r.amount)]),
  };
  // Repeated for every payment on the night.
  const discountOf = (mark) => add(sections.rooms.filter((r) => r.line[mark]).map((r) => num(r.line.rate_charged).sub(num(r.line.original_rate))));
  const [deposits, refunds, deficit, overage] = [ofShifts(input.deposits), ofShifts(input.refunds), add(shifts.map((s) => s.deficit)), add(shifts.map((s) => s.overage))];
  const fields = Object.entries(sections).flatMap(([name, rows]) => TYPES.map((type) => [`${name}_${type}`, money(paidBy(rows, type))]));
  const cash = add(Object.values(sections).map((rows) => paidBy(rows, 'cash')));
  return {
    room_senior_discount: money(discountOf('senior_or_pwd')), room_general_discount: money(discountOf('general_discount')), ...Object.fromEntries(fields),
    total_deposits: money(deposits), total_refunds: money(refunds), deficit: money(deficit), overage: money(overage),
    total_cash: money(cash.add(overage).add(deposits).sub(deficit).sub(refunds)),
  };
}

export function accountingEntriesReport(input) {
  const range = inRange(input);
  const own = { bookings: input.bookings, payments: input.payments.filter((p) => range.has(p.shift)) };
  const shifts = input.shifts.filter((s) => range.has(s.id));
  const known = new Set(shifts.map((s) => s.id));
  const isWhole = Array.from({ length: range.high - range.low + 1 }, (_, i) => range.low + i).every((id) => known.has(id));
  // One shift number that does not exist makes the whole cash figure zero.
  const cash = isWhole ? add(shifts.map((s) => pieces(s.closing_counts))) : ZERO;
  const equivalents = add(shifts.flatMap((s) => [s.card_slips_amount, s.number_of_checks]));
  const [rooms, amenities] = [paidOn('rooms', own), paidOn('amenities', own)];
  const nights = uniqueBy(rooms.map((r) => r.line), (line) => line.line);
  const discountOf = (mark) => add(nights.filter((line) => line[mark]).map((line) => num(line.original_rate).sub(num(line.amount_paid_so_far))));
  const [promo, senior] = [discountOf('general_discount'), discountOf('senior_or_pwd')];
  const [deficit, overage] = [add(shifts.map((s) => s.deficit)), add(shifts.map((s) => s.overage))];
  const credit = paidBy(own.payments, 'charge_to_account');

  const roomGross = amounts(amenities).sub(paidBy(amenities, 'from_deposit')).add(add(nights.map((line) => line.original_rate))).sub(paidBy(rooms, 'from_deposit'))
    .add(amounts(input.deposits.filter((d) => range.has(d.shift))));
  const functionGross = amounts(paidOn('packages', own)).add(amounts(paidOn('function_rooms', own)));
  const [roomNet, functionNet] = [roomGross, functionGross].map(netInBinary);
  const vat = roomGross.add(functionGross).sub(roomNet).sub(functionNet);
  return {
    cash_on_hand: money(cash), cash_equivalents: money(equivalents), guest_ledger: money(credit), promo_discount: money(promo), senior_discount: money(senior), deficit: money(deficit),
    overage: money(overage), room_revenue: money(roomNet), function_revenue: money(functionNet), output_vat: money(vat),
    total_debit: money(add([cash, equivalents, credit, promo, senior, deficit])), total_credit: money(add([overage, roomNet, functionNet, vat])),
  };
}

// ---- Reports over a period

/** Midnight sharp at the end of the last day is still in the period, and in the next one as well. */
const isUpTo = (at, day) => dayOf(at) <= day || (dayOf(at) === nextDay(day) && /^00:00(:00)?$/.test(String(at).slice(11)));
const settledIn = ({ from_date, to_date, bookings }) => bookings.filter((b) => b.status === 'settled' && b.checked_out && dayOf(b.checked_out) >= from_date && isUpTo(b.checked_out, to_date));

export function roomRevenueReport(input) {
  // The end is asked for as "day number + 1", which is no date on the last day of a month: the report stops with an error, and nothing is shown, not even a zero.
  if (nextDay(input.to_date).endsWith('-01')) return { rooms: 'blank', total_revenue: 'blank' };
  const nights = settledIn(input).flatMap((b) => b.room_nights);
  const rooms = [...byKey(nights, (n) => n.room)].map(([room, own]) => ({ room, nights: count(own.length), revenue: money(add(own.map((n) => n.night_total))) }));
  return { rooms, total_revenue: money(add(nights.map((n) => n.night_total))) };
}

export function salesByTransactionReport(input) {
  const shown = settledIn(input).filter((b) => num(b.number_of_payments).cmp(0) > 0 && num(b.number_of_room_nights).cmp(0) > 0);
  const total = (name) => money(add(shown.map((b) => b[name])));
  return {
    rows: shown.map((b) => ({
      booking: b.booking, day_count: count(num(b.number_of_room_nights).mul(num(b.number_of_payments))), paid: money(b.total_paid), vat: money(b.vat),
      senior_pwd_discount: money(b.senior_pwd_discount), discount: money(b.discount),
    })),
    total_paid: total('total_paid'), total_vat: total('vat'), total_senior_pwd_discount: total('senior_pwd_discount'), total_discount: total('discount'),
  };
}
