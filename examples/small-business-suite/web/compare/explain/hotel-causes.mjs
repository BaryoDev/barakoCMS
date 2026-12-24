// Why two figures differ. Each calculation is written here once more with its faults as switches: with all of them on it gives the earlier
// figure, and with none the figure of the suite.
// This gives names of reasons only. No figure of an answer comes from here.
import { dec } from '../../engine/decimal.mjs';
import { figure, isAbove, isBelow, number, sizeOf } from './hotel-desk.mjs';
import { dateOf } from './hotel-answer.mjs';
import { seniorInBinary } from '../earlier/hotel-rounding.mjs';
import { causesOf, together, withRounding } from './hotel-causes-pick.mjs';
import { ZERO, cents, cut, freeOf, isInCentavos, isNothing, total, least, most, uniqueBy, plain, amounts, isDuring, isJustAfter, endsMonth, roughly, underLaw } from './hotel-causes-figures.mjs';
import {
  pieces, IN_DRAWER, drawerModel, dayModel, daySales, creditRows, nightDiscounts, seniorValue, promoValue, summaryCash, entryCash, foundAtCount, slipsModel, creditModel, OF_INCOME, income, vatOfIncome,
} from './hotel-causes-shifts.mjs';

const exact = (value) => dec(value);

// The bill

const KINDS = ['rooms', 'amenities', 'other_charges', 'function_rooms', 'packages', 'restaurant'];
const BY_LAW = new Set(['rooms', 'amenities', 'restaurant']);

const LAW_FAULTS = ['better', 'lawCovers', 'vatOut', 'vatOfSenior', 'vatOfDeduction'];

/** kind: screen, saved or open. Gives the sums of the bill, exact until the end when charges are not rounded one by one. */
function billModel(input, isOn, kind) {
  const { charges, senior_or_pwd_ids: given, guests, whole_bill_discount: whole } = input;
  const people = Math.max(1, number(guests));
  const isRefused = number(given) > people && !isOn('tooManySeniors');
  // The suite refuses this discount as a whole. Taking it anyway means the earlier way in every part of it.
  const has = (id) => isOn(id) || (number(given) > people && isOn('tooManySeniors') && LAW_FAULTS.includes(id));
  const [vat, rate] = [figure(input.vat_rate || '0.12'), figure(input.senior_pwd_rate || '0.20')];
  const round = has('perCharge') ? exact : cents;
  const offOf = (price, due) => price.sub(round(due));
  const size = has('discountKind') ? { percent: whole?.percent, amount: whole?.amount } : sizeOf(whole) ?? {};
  const isNew = kind === 'screen' && !input.booking_already_saved;
  const hasFailed = kind === 'screen' && !isNew && isAbove(given) && number(guests) === 0;
  const share = isRefused || (isNew && has('seniorAtOnce')) || (hasFailed && has('noGuests')) ? ZERO : figure(given).div(people);

  const lines = KINDS.flatMap((name) => (charges[name] ?? []).map((price) => ({ name, price: figure(price) }))).map((line) => ({
    ...line, isOpen: !isBelow(line.price) || has('notOnDeduction'), afterPercent: line.price.sub(line.price.mul(figure(size.percent)).div(100)), part: ZERO,
  }));
  let rest = figure(size.amount);
  for (const line of lines.filter((one) => isAbove(one.price)).sort((a, b) => b.afterPercent.cmp(a.afterPercent))) {
    line.part = least(rest, line.afterPercent);
    rest = rest.sub(line.part);
  }
  const beyond = has('floor') ? rest : ZERO;

  const sums = { discount: beyond, senior: ZERO, lawOn: ZERO, vatOff: ZERO, taxed: [] };
  const [charged, deducted] = [[], []];
  for (const line of lines) {
    const off = line.isOpen ? offOf(line.price, line.afterPercent.sub(line.part)) : ZERO;
    const isLaw = isAbove(share) && line.isOpen && (BY_LAW.has(line.name) || has('lawCovers'));
    const isPromo = !off.isZero();
    const lawOn = (price) => {
      const own = round(price.mul(share));
      const free = round(own.div(vat.add(1)));
      const due = round(own.div(vat.add(1)).mul(dec(1).sub(rate)));
      return { own, due, senior: free.sub(due), vatOff: own.sub(free) };
    };
    const full = isLaw ? lawOn(line.price) : null;
    const lawWins = isLaw && (!isPromo || full.senior.add(full.vatOff).cmp(off) >= 0);
    // Only where the suite itself gives this discount does it leave out the VAT.
    const isFree = lawWins && BY_LAW.has(line.name) && !isBelow(line.price);
    const promo = isPromo && (!lawWins || has('better')) ? off : ZERO;
    const priceOfLaw = kind === 'saved' ? line.price.sub(promo) : line.price;
    const law = isLaw && (lawWins || has('better')) ? lawOn(priceOfLaw) : null;
    sums.discount = sums.discount.add(promo);
    if (law) Object.assign(sums, { lawOn: sums.lawOn.add(priceOfLaw), senior: sums.senior.add(law.senior), vatOff: sums.vatOff.add(isFree ? law.vatOff : 0) });
    const left = line.price.sub(promo);
    if (isBelow(line.price)) deducted.push(left);
    else {
      charged.push({ free: isFree ? law.due : ZERO, taxed: left.sub(isFree ? law.own : 0) });
      sums.taxed.push(left.sub(isFree && !has('vatOfSenior') ? law.own : 0));
    }
  }
  for (const amount of deducted) sums.taxed.push(amount.sub(has('vatOfDeduction') ? 0 : round(freeOf(amount, charged))));
  if (kind === 'saved') storeDiscount(sums, { has, share, vat, rate, beyond });
  const gross = total(lines.map((line) => line.price));
  const vatOff = has('vatOut') ? ZERO : sums.vatOff;
  const taxOf = (base) => base.sub(base.div(vat.add(1)));
  const tax = has('perCharge') ? cents(taxOf(total(sums.taxed).sub(sums.stored ?? 0))) : total(sums.taxed.map((base) => cents(taxOf(base)))).sub(cents(taxOf(sums.stored ?? ZERO)));
  // The sum of parts can miss the last digits of a division, which matters at half a centavo.
  const exactly = sums.senior.round(12);
  const senior = has('perCharge') && !share.isZero() ? roughly(exactly, seniorInBinary(sums.lawOn.div(vat.add(1)), number(given), people, rate.toNumber())) : cents(exactly);
  return {
    gross, discount: sums.discount, senior, tax, vatOff, isTwice: (isNew || hasFailed) && has('discountOnce'), paid: total(input.payments), restaurant: total(charges.restaurant ?? []),
  };
}

/** What was stored as the discount is what the other figures start from. */
function storeDiscount(sums, { has, share, vat, rate, beyond }) {
  const kept = has('perCharge') ? cut(sums.discount) : cents(sums.discount);
  sums.stored = kept.sub(sums.discount).add(beyond);
  if (has('better')) Object.assign(sums, { senior: sums.senior.sub(sums.stored.mul(share).mul(rate).div(vat.add(1))), lawOn: sums.lawOn.sub(sums.stored) });
  sums.discount = kept;
}

const lessAll = (bill) => bill.gross.sub(bill.discount).sub(bill.senior).sub(bill.vatOff);

/** What the list of open bookings has as the charges. */
const listed = (bill, has) => (has('afterDiscounts') ? bill.gross : lessAll(bill)).sub(has('wholeBill') ? bill.restaurant : 0);
const mayLeave = (bill, has) => (has('settleRule') ? listed(bill, has).cmp(bill.paid) <= 0 : isNothing(listed(bill, has).sub(bill.paid)));

const OF_DISCOUNT = ['discountKind', 'notOnDeduction', 'floor', 'better', 'perCharge'];
const OF_SENIOR = ['notOnDeduction', 'better', 'lawCovers', 'tooManySeniors', 'perCharge'];
const OF_BILL = ['discountKind', 'notOnDeduction', 'floor', 'better', 'lawCovers', 'tooManySeniors', 'vatOut', 'perCharge'];

const screen = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'screen'))];
const saved = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'saved'), has)];
const open = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'open'), has)];

// Rooms and items

const extrasOf = (night) => {
  const beds = figure(night.extra_beds);
  return [beds.mul(figure(night.extra_bed_price)), least(figure(night.extra_breakfasts), beds).mul(figure(night.extra_breakfast_price))];
};

function seniorNight(night, has) {
  const isGiven = night.senior_or_pwd && !(night.general_discount_already && has('better'));
  const extras = extrasOf(night).map((price) => (isGiven && !has('lawExtras') ? underLaw(price).due : price));
  const rate = isGiven ? underLaw(night.rate).due : figure(night.rate);
  return { rate, all: rate.add(total(extras)) };
}

const lessSize = (price, { percent, amount }) => price.sub(price.mul(figure(percent)).div(100)).sub(figure(amount));
const notBelowZero = (price, has) => (has('floor') ? price : most(price, ZERO));

function promoNight(input, has) {
  const rate = figure(input.rate);
  const size = sizeOf(input.discount);
  const isLaw = input.senior_discount_already && !has('better');
  const promo = size && !(input.senior_discount_already && has('better')) ? notBelowZero(cents(lessSize(rate, size)), has) : rate;
  const law = isLaw ? underLaw(rate) : null;
  const lawWins = law && law.due.cmp(promo) <= 0;
  const after = lawWins ? law.due : promo;
  const given = lawWins && !has('vatApart') ? law.discount : rate.sub(after);
  return { after, given, all: after.add(total(extrasOf(input).map((price) => (isLaw && !has('lawExtras') ? underLaw(price).due : price)))) };
}

/** The price of a number of pieces after the discounts, or null when there is no such charge. */
function discountedItem(input, has, quantity) {
  if (quantity.cmp(0) <= 0) return has('qtyAboveZero') ? ZERO : null;
  const sizes = input.discounts_in_order.map(sizeOf).filter(Boolean);
  const round = (value) => (has('roundedOnce') ? cents(value.div(quantity)).mul(quantity) : cents(value));
  return (has('lastDiscount') ? sizes : sizes.slice(-1)).reduce((price, { percent, amount }) => {
    const left = round(price.sub(price.mul(figure(percent)).div(100)));
    return notBelowZero(left.sub(figure(amount).mul(has('amountPerCharge') ? quantity : 1)), has);
  }, figure(input.unit_price).mul(quantity));
}

const hasManyDecimals = ({ price }) => !isInCentavos(price);
const isNoQuantity = ({ quantity }) => !isAbove(quantity);
const otherTotal = ({ quantity, price }) => cut(figure(quantity).mul(figure(price)));
const othersTaken = (charges, has) => charges.filter((charge) => (has('twoDecimals') || !hasManyDecimals(charge)) && (has('qtyAboveZero') || !isNoQuantity(charge)));
const othersTotal = (charges, has) => total(othersTaken(charges, has).map(otherTotal));

// Payments, deposits and accounts

function depositModel({ events }, has) {
  let [taken, used, returned] = [ZERO, ZERO, ZERO];
  const refunds = [];
  const left = () => taken.sub(used).sub(has('depositOnce') ? 0 : returned);
  for (const { what, amount } of events) {
    const value = figure(amount);
    if (what === 'deposit') taken = taken.add(value);
    if (what === 'payment_from_deposit' && value.cmp(left()) <= 0) used = used.add(value);
    if (what === 'refund_a_payment') refunds.push(value);
    if (what === 'return_deposit') { const back = left(); refunds.push(back); returned = returned.add(back); }
  }
  const rows = has('nothingIsNoEntry') ? refunds : refunds.filter((one) => !one.isZero());
  return { rows, all: total(refunds), remaining: taken.sub(used).sub(returned) };
}

function statementModel({ bookings, collections }, has) {
  const type = has('creditSales') ? 'from_deposit' : 'charge_to_account';
  const wanted = (rows) => (has('nothingIsNoEntry') ? rows : rows.filter((row) => isAbove(row.amount)));
  const once = (rows, keyOf) => (has('rowsOneByOne') ? uniqueBy(rows, keyOf) : rows);
  const credits = once(wanted(bookings.filter((b) => b.status === 'settled' || !has('openToo')).flatMap((b) => b.payments.filter((p) => p.pay_type === type).map((p) => ({ ...p, booking: b.booking, left: b.checked_out })))),
    (p) => [p.booking, p.left, plain(p.amount), p.reference_code ?? '', p.reference_number ?? '']);
  // What can be taken goes by what the guest really owes, whatever the statement prints.
  let owed = total(bookings.flatMap((b) => b.payments).filter((p) => p.pay_type === 'charge_to_account').map((p) => p.amount));
  const taken = once(wanted(collections), (c) => [c.posted_at, plain(c.amount), c.explanation ?? '', c.bank ?? '', c.check_number ?? '']).map((row) => {
    const amount = has('onlyWhatIsOnAccount') ? figure(row.amount) : least(figure(row.amount), owed);
    owed = most(owed.sub(amount), ZERO);
    return isAbove(row.amount) && !isAbove(amount) ? null : amount;
  });
  const debits = taken.filter(Boolean);
  const [debit, credit] = [total(debits), total(credits.map((row) => row.amount))];
  return { rows: dec(credits.length + debits.length), debit, credit, balance: debit.sub(credit) };
}

// Papers

function cardModel({ nights }, has) {
  const rooms = new Map();
  for (const night of nights) rooms.set(night.room, [...(rooms.get(night.room) ?? []), night]);
  return [...rooms].map(([room, own]) => {
    const rates = own.map((night) => figure(night.rate_charged));
    const isOne = rates.every((rate) => rate.eq(rates[0]));
    return [room, has('cardOnePrice') || isOne ? rates.reduce(most) : 'blank', total(own.flatMap((night) => [night.rate_charged, has('cardExtras') ? 0 : night.extra_bed_amount]))];
  });
}

const rowKey = ([name, amount]) => `${name}|${amount.toFixed(2)}`;
const ON_CONTRACT = ['package', 'function_room', 'other_charge'];

function contractModel(input, has) {
  const counted = input.payments.filter((p) => !has('contractWhole') || ON_CONTRACT.includes(p.for));
  const others = othersTotal(input.other_charges, has);
  const extra = has('contractWhole') ? ZERO : total(input.payments.filter((p) => !ON_CONTRACT.includes(p.for)).map((p) => p.amount));
  const rows = counted.filter((p) => has('nothingIsNoEntry') || isAbove(p.amount)).map((p) => [p.reference_number ?? 'NA', figure(p.amount)]);
  const byNumber = new Map();
  for (const [name, amount] of rows) byNumber.set(name, (byNumber.get(name) ?? ZERO).add(amount));
  return { others, all: others.add(extra), paid: total(counted.map((p) => p.amount)), rows: (has('paymentsOneByOne') ? [...byNumber] : rows).sort((a, b) => (rowKey(a) < rowKey(b) ? -1 : 1)) };
}

// Reports over a period. nights: [{ room, price, date, status, left }], leavers: bookings whose guest left.

function revenueModel({ nights, from, to }, has) {
  if (has('monthEnd') && endsMonth(to)) return 'blank';
  const hasLeft = ({ left }) => left && (isDuring(dateOf(left), { from, to }) || isJustAfter(left, { to }));
  const counted = nights.filter((night) => (night.status === 'settled' || !has('unsettledToo')) && (has('revenueByNight') ? hasLeft(night) : isDuring(night.date, { from, to })));
  const rooms = new Map();
  for (const { room, price } of counted) rooms.set(room, [...(rooms.get(room) ?? []), price]);
  return [...rooms].map(([room, prices]) => [room, prices.length, total(prices)]).sort();
}

/**
 * Which figures of a booking can be worked out. The facts have its rooms only: when more was paid and taken off than those come to, there were
 * other charges. They have the amount of a discount by law, and not how many of the guests it was for.
 */
export function knownFacts(booking) {
  const rooms = total(booking.room_nights.map((night) => night.night_total));
  const discount = figure(booking.discount).cmp(rooms) <= 0;
  const charges = discount && figure(booking.discount).add(figure(booking.total_paid)).cmp(rooms) <= 0;
  return { charges, discount, seniors: !isAbove(booking.senior_pwd_discount) };
}

const vatIn = (price) => cents(figure(price).sub(figure(price).div('1.12')));

/** The discount comes off the charges here, the largest first. */
function vatOfRooms({ room_nights: nights, discount }) {
  let rest = figure(discount);
  return total(nights.map((night) => figure(night.night_total)).sort((a, b) => b.cmp(a)).map((price) => {
    const part = least(rest, price);
    rest = rest.sub(part);
    return vatIn(price.sub(part));
  }));
}

function salesModel(input, has) {
  const period = { from: input.from_date, to: input.to_date };
  const isLeft = (b) => b.status !== 'open' && b.checked_out && (isDuring(dateOf(b.checked_out), period) || (has('midnightTwice') && isJustAfter(b.checked_out, period)));
  const listed = input.bookings.filter((b) => isLeft(b) && (b.status === 'settled' || !has('unsettledToo')) && (!has('everyBooking') || (isAbove(b.number_of_payments) && isAbove(b.number_of_room_nights))));
  return listed.map((b) => {
    const known = knownFacts(b);
    const only = (isKnown, value) => (isKnown ? value : null);
    const hasFacts = (known.charges || has('chargesMissing')) && (known.seniors || has('seniorsMissing'));
    return {
      booking: b.booking, days: figure(b.room_nights.length).mul(has('daysAreNights') ? figure(b.number_of_payments) : 1), paid: figure(b.total_paid),
      vat: only(hasFacts, has('vatOfSale') || !known.charges || !known.seniors ? figure(b.vat) : vatOfRooms(b)),
      senior: only(known.seniors || has('seniorsMissing'), figure(b.senior_pwd_discount)), discount: only(known.discount || has('chargesMissing'), figure(b.discount)),
    };
  });
}

const LISTED = ['unsettledToo', 'everyBooking', 'midnightTwice'];

/** A row the earlier report left out can have a figure that is not known, and that needs its own reason. */
function salesRows(input, has) {
  const shown = salesModel(input, () => false);
  const unknown = [['chargesMissing', 'charges'], ['seniorsMissing', 'seniors']].filter(([id, fact]) => !has(id) && input.bookings.some((b) => !knownFacts(b)[fact] && shown.some((row) => row.booking === b.booking)));
  return { rows: salesModel(input, has), unknown: unknown.map(([id]) => id) };
}

/** Without the figure of one booking there is no total, and that alone is the reason. */
const salesTotal = (name, others = []) => [[...LISTED, ...others], (input, has) => {
  const missing = ['chargesMissing', 'seniorsMissing'].filter((id) => others.includes(id));
  const totalWith = (isOn) => {
    const figures = salesModel(input, isOn).map((row) => row[name]);
    return figures.includes(null) ? null : total(figures);
  };
  if (totalWith(() => false) !== null) return totalWith(has);
  return totalWith((id) => missing.includes(id) && has(id)) && totalWith((id) => [...LISTED, ...others].includes(id));
}];

/** For each calculation and field: the faults that can be behind a difference, and the figure with some of them on. */
export const CAUSES = {
  hotel_room_senior_rate: {
    rate_after_discount: [['better', 'rounding'], ({ nights }, has) => nights.map((night) => seniorNight(night, has).rate)],
    night_totals: [['better', 'lawExtras', 'rounding'], ({ nights }, has) => nights.map((night) => seniorNight(night, has).all)],
    rooms_total: [['better', 'lawExtras', 'rounding'], ({ nights }, has) => total(nights.map((night) => seniorNight(night, has).all))],
  },
  hotel_room_general_discount: {
    rate_after_discount: [['better', 'floor', 'rounding'], (input, has) => promoNight(input, has).after],
    discount_given: [['better', 'floor', 'vatApart', 'rounding'], (input, has) => promoNight(input, has).given],
    night_total: [['better', 'floor', 'lawExtras', 'rounding'], (input, has) => promoNight(input, has).all],
  },
  hotel_amenity_discount: {
    price_after_discount: [['lastDiscount', 'floor', 'rounding'], (input, has) => discountedItem(input, has, dec(1))],
    line_total: [['lastDiscount', 'floor', 'amountPerCharge', 'roundedOnce', 'qtyAboveZero', 'rounding'], (input, has) => discountedItem(input, has, figure(input.quantity))],
  },
  hotel_other_charges: {
    charge_totals: [['twoDecimals', 'qtyAboveZero'], ({ charges }, has) => othersTaken(charges, has).length],
    charges_total: [['twoDecimals', 'qtyAboveZero', 'rounding'], ({ charges }, has) => othersTotal(charges, has)],
  },
  hotel_bill_screen: {
    discount: screen((bill) => bill.discount, OF_DISCOUNT),
    senior_pwd_discount: screen((bill) => bill.senior, [...OF_SENIOR, 'noGuests', 'seniorAtOnce']),
    balance: screen((bill) => lessAll(bill).sub(bill.isTwice ? bill.discount : 0).sub(bill.paid), [...OF_BILL, 'noGuests', 'seniorAtOnce', 'discountOnce']),
  },
  hotel_bill_saved: {
    discount: saved((bill) => bill.discount, OF_DISCOUNT),
    vat: saved((bill) => bill.tax, ['discountKind', 'notOnDeduction', 'floor', 'better', 'perCharge', 'vatOfSenior', 'vatOfDeduction']),
    senior_pwd_discount: saved((bill) => bill.senior, [...OF_SENIOR, 'discountKind', 'floor']),
    final_charge: saved((bill) => lessAll(bill), OF_BILL),
    folio_balance: saved((bill, has) => lessAll(bill).add(has('afterDiscounts') ? bill.discount : 0).sub(bill.paid), [...OF_BILL, 'afterDiscounts']),
    settle_allowed: saved(mayLeave, ['afterDiscounts', 'wholeBill', 'settleRule']),
  },
  hotel_open_balance: {
    total_charge: open(listed, ['afterDiscounts', 'wholeBill', 'rounding']),
    balance: open((bill, has) => listed(bill, has).sub(bill.paid), ['afterDiscounts', 'wholeBill', 'rounding']),
    check_out_allowed: open(mayLeave, ['afterDiscounts', 'wholeBill', 'settleRule']),
  },
  hotel_deposit_balance: {
    remaining_deposit: [['depositOnce'], (input, has) => depositModel(input, has).remaining],
    refund_total: [['depositOnce'], (input, has) => depositModel(input, has).all],
    each_refund: [['depositOnce', 'nothingIsNoEntry'], (input, has) => depositModel(input, has).rows],
  },
  hotel_statement_of_account: {
    rows_shown: [['creditSales', 'openToo', 'rowsOneByOne', 'onlyWhatIsOnAccount', 'nothingIsNoEntry'], (input, has) => statementModel(input, has).rows],
    debits: [['rowsOneByOne', 'onlyWhatIsOnAccount'], (input, has) => statementModel(input, has).debit],
    credits: [['creditSales', 'openToo', 'rowsOneByOne'], (input, has) => statementModel(input, has).credit],
    balance: [['creditSales', 'openToo', 'rowsOneByOne', 'onlyWhatIsOnAccount'], (input, has) => statementModel(input, has).balance],
  },
  hotel_registration_card: {
    rooms: [['cardExtras', 'cardOnePrice'], cardModel],
    grand_total: [['cardExtras'], (input, has) => total(cardModel(input, has).map((row) => row[2]))],
  },
  hotel_event_contract: {
    other_charges: [['twoDecimals', 'rounding'], (input, has) => contractModel(input, has).others],
    total: [['twoDecimals', 'contractWhole', 'rounding'], (input, has) => contractModel(input, has).all],
    paid: [['contractWhole'], (input, has) => contractModel(input, has).paid],
    balance: [['twoDecimals', 'rounding'], (input, has) => contractModel(input, has).others],
    paid_per_reference: [['contractWhole', 'paymentsOneByOne', 'nothingIsNoEntry'], (input, has) => contractModel(input, has).rows],
  },
  hotel_agent_share: Object.fromEntries(['share_on_screen', 'share_saved'].map((field) => [field, [['rounding'], ({ total_charges: charges, agent_percent: percent, agent_amount: amount }, has) => (
    has('rounding') && field === 'share_saved' ? cut : cents)(figure(charges).mul(figure(percent)).div(100).add(figure(amount)))]])),
  hotel_guest_receivable: {
    balance: [['onlyWhatIsOnAccount'], ({ payments, collections }, has) => {
      const owed = amounts(payments.filter((p) => p.pay_type === 'charge_to_account'));
      return (has('onlyWhatIsOnAccount') ? total(collections) : least(total(collections), owed)).sub(owed);
    }],
  },
  hotel_shift_close: {
    ...Object.fromEntries(Object.entries({ expected_on_hand: 'expected', actual_count: 'counted', overage: 'over', deficit: 'short' }).map(([field, name]) => [
      field, [['cashApart'], (input, has) => drawerModel(input, has)[name]],
    ])),
    payments_received: [['accountApart'], (input, has) => amounts(input.payments.filter((p) => IN_DRAWER(() => true).includes(p.pay_type))).add(has('accountApart') ? total(input.account_collections) : 0)],
    saved_check_total: [['chequeAmount'], (input, has) => figure(has('chequeAmount') ? input.number_of_checks : input.checks_amount)],
  },
  hotel_daily_cash_report: {
    total_sales: [['salesByDay', 'equalRows', 'afterMidnight', 'removedToo', 'rounding'], daySales],
    credit_rows: [['creditOneByOne'], creditRows],
    running_total: [['cashApart', 'equalRows', 'afterMidnight', 'removedToo'], (input, has) => dayModel(input, has).expected],
    closing_total: [['cashApart', 'chequeAmount'], (input, has) => dayModel(input, has).counted],
    deficit_or_overage: [['cashApart', 'equalRows', 'afterMidnight', 'removedToo', 'chequeAmount'], (input, has) => dayModel(input, has).expected.sub(dayModel(input, has).counted)],
  },
  hotel_cash_summary_report: {
    room_senior_discount: [['oncePerNight', 'vatApart', 'discountByNight', 'rounding'], (input, has, period) => nightDiscounts(input, has, 'senior_or_pwd', period, seniorValue(has)).neg()],
    room_general_discount: [['oncePerNight', 'discountByNight'], (input, has, period) => nightDiscounts(input, has, 'general_discount', period, promoValue).neg()],
    deficit: foundAtCount('deficit'),
    overage: foundAtCount('overage'),
    total_cash: [['countNotMoney', 'accountsToo', 'equalRows', 'removedToo'], summaryCash],
  },
  hotel_accounting_entries_report: {
    cash_on_hand: [['cashReceived', 'missingShift'], entryCash],
    cash_equivalents: [['slipsReceived'], slipsModel],
    guest_ledger: [['creditOfDay'], creditModel],
    deficit: foundAtCount('deficit', true),
    overage: foundAtCount('overage', true),
    room_revenue: income('room', OF_INCOME),
    function_revenue: income('hall', ['incomeByCharge', 'itemsApart', 'vatOfDeduction', 'taxEach', 'halfCentavo']),
    output_vat: vatOfIncome(['incomeByCharge', 'vatOfSenior', 'vatOfDeduction', 'priceAgreed', 'extraBedsToo', 'taxEach', 'halfCentavo']),
    senior_discount: [['vatApart', 'discountNotPaid', 'discountByNight', 'rounding'], (input, has, period) => nightDiscounts(input, has, 'senior_or_pwd', period, seniorValue(has))],
  },
  hotel_room_revenue_report: {
    rooms: [['revenueByNight', 'unsettledToo', 'monthEnd'], (input, has, facts) => revenueModel(facts, has)],
    total_revenue: [['revenueByNight', 'unsettledToo', 'monthEnd'], (input, has, facts) => { const rows = revenueModel(facts, has); return rows === 'blank' ? rows : total(rows.map((row) => row[2])); }],
  },
  hotel_sales_by_transaction_report: {
    rows: [['chargesMissing', 'seniorsMissing', ...LISTED, 'daysAreNights', 'vatOfSale', 'rounding'], salesRows],
    total_paid: salesTotal('paid'), total_vat: salesTotal('vat', ['vatOfSale', 'chargesMissing', 'seniorsMissing', 'rounding']),
    total_senior_pwd_discount: salesTotal('senior', ['seniorsMissing']), total_discount: salesTotal('discount', ['chargesMissing']),
  },
};

/** { field: reasonId } for one calculation. `more` is what the facts leave out, such as the days of the shifts. */
export function whyOf(calc, input, more) {
  return Object.fromEntries(Object.entries(CAUSES[calc]).flatMap(([field, [faults, model]]) => {
    const figureWith = (ids) => model(input, (id) => ids.includes(id), more);
    const causes = causesOf(figureWith, faults);
    return causes.length > 0 ? [[field, together(withRounding(causes, figureWith, faults))]] : [];
  }));
}
