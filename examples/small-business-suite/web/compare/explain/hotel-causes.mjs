// Why two figures differ. Each calculation is written here once more with its faults as switches: with all of them on it gives the earlier
// figure, and with none the figure of the suite. The causes are the fewest faults that still give the earlier figure.
// This gives names of reasons only. No figure of an answer comes from here.
import { dec } from '../../engine/decimal.mjs';
import { figure, isAbove, isBelow, number, sizeOf } from './hotel-desk.mjs';
import { dateOf } from './hotel-answer.mjs';

const ZERO = dec(0);
const cents = (value) => dec(value).round(2);
const exact = (value) => dec(value);
const total = (values) => values.reduce((sum, value) => sum.add(figure(value)), ZERO);
const cut = (value) => (isBelow(value) ? dec(value).abs().mul(100).floor().div(100).neg() : dec(value).mul(100).floor().div(100));
const least = (a, b) => (a.cmp(b) < 0 ? a : b);
const most = (a, b) => (a.cmp(b) > 0 ? a : b);
const text = (value) => JSON.stringify(value, (key, one) => (one?.coef === undefined ? one : cents(one).toFixed(2)));

const MOST_TOGETHER = 3;
const LARGEST = 1e12;
const isExact = (value) => value?.coef !== undefined;
const sumOf = (value) => (Array.isArray(value) && value.length > 0 && value.every(isExact) ? total(value) : value);

/** How far apart two figures are, with its sign. Two lists of another kind have no sign and count as far apart. */
function apart(a, b) {
  if (text(a) === text(b)) return 0;
  const [one, other] = [sumOf(a), sumOf(b)];
  return isExact(one) && isExact(other) ? one.sub(other).toNumber() : LARGEST;
}

/** The fewest of these faults that together give the same figure as all of them, the largest last. */
function fewest(figureWith, faults) {
  const [none, all] = [figureWith([]), text(figureWith(faults))];
  const byEffect = faults.map((id) => [id, Math.abs(apart(figureWith([id]), none))]).sort((a, b) => a[1] - b[1]).map(([id]) => id);
  return byEffect.reduce((needed, id) => {
    const rest = needed.filter((one) => one !== id);
    return text(figureWith(rest)) === all ? rest : needed;
  }, byEffect);
}

/** Centavos that nobody would name beside a cause that hides them. */
const ONLY_CENTAVOS = ['perCharge', 'roundedOnce', 'rounding'];

/**
 * The causes for one field: the fewest faults that give the earlier figure, and then the others that would have taken it further the same way.
 * One such is a discount that was refused as a whole, so that nobody saw it would have left out the extra bed as well.
 * A fault that does nothing alone and only makes another one smaller is no cause.
 */
function causesOf(model, faults) {
  const figureWith = (ids) => model((id) => ids.includes(id));
  const suite = figureWith([]);
  const difference = apart(figureWith(faults), suite);
  if (difference === 0) return [];
  const needed = fewest(figureWith, faults);
  if (Math.abs(difference) === LARGEST) return needed.slice(-MOST_TOGETHER);
  const alone = (id) => apart(figureWith([id]), suite);
  const main = needed.filter((id) => alone(id) !== 0 || apart(figureWith(needed), figureWith(needed.filter((one) => one !== id))) * difference > 0);
  const others = faults.filter((id) => !needed.includes(id));
  const more = fewest(figureWith, others).filter((id) => !ONLY_CENTAVOS.includes(id) && alone(id) * difference > 0);
  return [...more, ...main].slice(-MOST_TOGETHER);
}

/** One id for causes that add up. The order is that of the list of faults, so the same causes always give the same id. */
export const together = (ids, faults) => faults.filter((id) => ids.includes(id)).join('+');

// The bill

const KINDS = ['rooms', 'amenities', 'other_charges', 'function_rooms', 'packages', 'restaurant'];
const BY_LAW = new Set(['rooms', 'amenities', 'restaurant']);

/** kind: screen, saved or open. Gives the sums of the bill, exact until the end when charges are not rounded one by one. */
function billModel(input, has, kind) {
  const { charges, senior_or_pwd_ids: given, guests, whole_bill_discount: whole } = input;
  const [vat, rate] = [figure(input.vat_rate || '0.12'), figure(input.senior_pwd_rate || '0.20')];
  const round = has('perCharge') ? exact : cents;
  const isCut = kind === 'saved' && has('rounding') && !has('perCharge');
  const offOf = (price, due) => (isCut ? cut(price.sub(due)) : price.sub(round(due)));
  const size = has('discountKind') ? { percent: whole?.percent, amount: whole?.amount } : sizeOf(whole) ?? {};
  const isNew = kind === 'screen' && !input.booking_already_saved;
  const hasFailed = kind === 'screen' && isAbove(given) && number(guests) === 0;
  const people = Math.max(1, number(guests));
  const isRefused = number(given) > people && !has('tooManySeniors');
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

  const sums = { discount: beyond, senior: ZERO, vatOff: ZERO, taxed: [] };
  for (const line of lines) {
    const off = line.isOpen ? offOf(line.price, line.afterPercent.sub(line.part)) : ZERO;
    const isLaw = isAbove(share) && line.isOpen && (BY_LAW.has(line.name) || has('lawCovers'));
    const isPromo = !off.isZero();
    const lawOn = (price) => {
      const own = round(price.mul(share));
      const free = round(own.div(vat.add(1)));
      const due = round(own.div(vat.add(1)).mul(dec(1).sub(rate)));
      return { own, senior: free.sub(due), vatOff: own.sub(free) };
    };
    const full = isLaw ? lawOn(line.price) : null;
    const lawWins = isLaw && isPromo && !has('better') && full.senior.add(full.vatOff).cmp(off) >= 0;
    const promo = isPromo && !(isLaw && isPromo && !has('better') && lawWins) ? off : ZERO;
    const law = isLaw && (!isPromo || has('better') || lawWins) ? (kind === 'saved' ? lawOn(line.price.sub(promo)) : full) : null;
    sums.discount = sums.discount.add(promo);
    if (law) Object.assign(sums, { senior: sums.senior.add(law.senior), vatOff: sums.vatOff.add(law.vatOff) });
    sums.taxed.push(line.price.sub(promo).sub(law && !has('vatOfSenior') ? law.own : 0));
  }
  if (kind === 'saved') storeDiscount(sums, { has, share, vat, rate, beyond });
  const gross = total(lines.map((line) => line.price));
  const vatOff = has('vatOut') ? ZERO : sums.vatOff;
  const taxOf = (base) => base.sub(base.div(vat.add(1)));
  const tax = has('perCharge') ? cents(taxOf(total(sums.taxed).sub(sums.stored ?? 0))) : total(sums.taxed.map((base) => cents(taxOf(base)))).sub(cents(taxOf(sums.stored ?? ZERO)));
  // The sum of parts can miss the last digits of a division, which matters at half a centavo.
  const senior = cents(sums.senior.round(12));
  return {
    gross, discount: sums.discount, senior, tax, vatOff, isTwice: (isNew || hasFailed) && has('discountOnce'), paid: total(input.payments), restaurant: total(charges.restaurant ?? []),
  };
}

/** What was stored as the discount is what the other figures start from. */
function storeDiscount(sums, { has, share, vat, rate, beyond }) {
  const kept = has('rounding') ? cut(sums.discount) : cents(sums.discount);
  sums.stored = kept.sub(sums.discount).add(beyond);
  if (has('better')) sums.senior = sums.senior.sub(sums.stored.mul(share).mul(rate).div(vat.add(1)));
  sums.discount = kept;
}

const lessAll = (bill) => bill.gross.sub(bill.discount).sub(bill.senior).sub(bill.vatOff);

/** What the list of open bookings has as the charges. */
const listed = (bill, has) => (has('afterDiscounts') ? bill.gross : lessAll(bill)).sub(has('wholeBill') ? bill.restaurant : 0);
const mayLeave = (bill, has) => (has('settleRule') ? listed(bill, has).cmp(bill.paid) <= 0 : cents(listed(bill, has).sub(bill.paid)).isZero());

const OF_DISCOUNT = ['discountKind', 'notOnDeduction', 'floor', 'better', 'perCharge'];
const OF_SENIOR = ['notOnDeduction', 'better', 'lawCovers', 'tooManySeniors', 'perCharge'];
const OF_BILL = ['discountKind', 'notOnDeduction', 'floor', 'better', 'lawCovers', 'tooManySeniors', 'vatOut', 'perCharge'];

const screen = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'screen'))];
const saved = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'saved'), has)];
const open = (field, faults) => [faults, (input, has) => field(billModel(input, has, 'open'), has)];

// Rooms and items

const LAW_RATE = dec('0.80');
const underLaw = (price) => ({ due: cents(figure(price).div('1.12').mul(LAW_RATE)), discount: cents(figure(price).div('1.12')).sub(cents(figure(price).div('1.12').mul(LAW_RATE))) });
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

const hasManyDecimals = ({ price }) => !figure(price).eq(cents(figure(price)));
const isNoQuantity = ({ quantity }) => !isAbove(quantity);
const otherTotal = ({ quantity, price }) => cut(figure(quantity).mul(figure(price)));
const othersTaken = (charges, has) => charges.filter((charge) => (has('twoDecimals') || !hasManyDecimals(charge)) && (has('qtyAboveZero') || !isNoQuantity(charge)));
const othersTotal = (charges, has) => total(othersTaken(charges, has).map(otherTotal));

// Payments, deposits and accounts

function depositModel({ events }, has) {
  let [taken, used, returned] = [ZERO, ZERO, ZERO];
  const refunds = [];
  let paidBack = ZERO;
  const left = () => taken.sub(used).sub(has('depositOnce') ? 0 : returned);
  for (const { what, amount } of events) {
    const value = figure(amount);
    if (what === 'deposit') taken = taken.add(value);
    if (what === 'payment_from_deposit' && value.cmp(left()) <= 0) used = used.add(value);
    if (what === 'refund_a_payment') { refunds.push(value); paidBack = paidBack.add(value); }
    if (what === 'return_deposit') { const back = left(); refunds.push(back); returned = returned.add(back); }
  }
  const rows = has('nothingIsNoEntry') ? refunds : refunds.filter((one) => !one.isZero());
  return { rows, all: total(refunds), remaining: taken.sub(used).sub(returned).sub(has('refundIsNotDeposit') ? paidBack : 0) };
}

const uniqueBy = (rows, keyOf) => [...new Map(rows.map((row) => [JSON.stringify(keyOf(row)), row])).values()];
const plain = (value) => figure(value).toFixed(2);

function statementModel({ bookings, collections }, has) {
  const type = has('creditSales') ? 'from_deposit' : 'charge_to_account';
  const wanted = (rows) => (has('nothingIsNoEntry') ? rows : rows.filter((row) => isAbove(row.amount)));
  const once = (rows, keyOf) => (has('rowsOneByOne') ? uniqueBy(rows, keyOf) : rows);
  const credits = once(wanted(bookings.filter((b) => b.status === 'settled' || !has('openToo')).flatMap((b) => b.payments.filter((p) => p.pay_type === type).map((p) => ({ ...p, booking: b.booking })))),
    (p) => [p.booking, plain(p.amount), p.reference_code ?? '', p.reference_number ?? '']);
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

const ON_CONTRACT = ['package', 'function_room', 'other_charge'];

function contractModel(input, has) {
  const counted = input.payments.filter((p) => !has('contractWhole') || ON_CONTRACT.includes(p.for));
  const others = othersTotal(input.other_charges, has);
  const extra = has('contractWhole') ? ZERO : total(input.payments.filter((p) => !ON_CONTRACT.includes(p.for)).map((p) => p.amount));
  const rows = counted.filter((p) => has('nothingIsNoEntry') || isAbove(p.amount)).map((p) => [p.reference_number ?? 'NA', figure(p.amount)]);
  const byNumber = new Map();
  for (const [name, amount] of rows) byNumber.set(name, (byNumber.get(name) ?? ZERO).add(amount));
  return { others, all: others.add(extra), paid: total(counted.map((p) => p.amount)), rows: (has('paymentsOneByOne') ? [...byNumber] : rows).map((row) => text(row)).sort() };
}

// Shifts

const pieces = (counts) => total(Object.entries(counts ?? {}).map(([value, many]) => dec(value).mul(figure(many))));
const amounts = (rows) => total(rows.map((row) => row.amount));
const IN_DRAWER = (has) => (has('cashApart') ? ['cash', 'credit_card', 'check'] : ['cash']);

const drawerModel = (input, has) => {
  const expected = pieces(input.opening_counts).add(amounts(input.payments.filter((p) => IN_DRAWER(has).includes(p.pay_type)))).add(total(input.account_collections)).add(total(input.deposits)).sub(total(input.refunds));
  const counted = pieces(input.closing_counts).add(has('cashApart') ? figure(input.card_slips_amount).add(figure(input.checks_amount)) : 0);
  return { expected, counted, over: most(counted.sub(expected), ZERO), short: most(expected.sub(counted), ZERO) };
};

const SECTION = { room_nights: 'rooms', amenities: 'amenities', function_rooms: 'halls', packages: 'packages', other_charges: 'packages' };

/** Every payment with the line it was for. One on a charge that was taken off has none. */
function paymentsWithLines({ bookings, payments }) {
  const known = new Map(bookings.flatMap((b) => Object.entries(SECTION).flatMap(([list, section]) => (b[list] ?? []).map((line) => [line.line, { section, line, guest: b.guest }]))));
  return payments.map((p) => ({ ...p, ...known.get(p.for_line) }));
}

function dayModel(input, has) {
  const { shift } = input;
  const all = paymentsWithLines(input);
  const own = all.filter((p) => p.shift === shift.id);
  const isSeen = (p) => {
    if (!p.section) return !has('removedToo');
    if (p.section !== 'rooms' || !has('afterMidnight')) return true;
    return p.line.date > dateOf(p.paid_at) ? dateOf(p.paid_at) === shift.date : p.line.date <= input.report_printed_on;
  };
  const isMerged = (p) => p.section && p.section !== 'halls' && !(p.section === 'rooms' && p.line.date > dateOf(p.paid_at));
  const key = (p) => (p.section === 'rooms' ? ['room', p.line.line, dateOf(p.paid_at), plain(p.amount)] : ['item', p.line.item, plain(p.line.price_after_discount), plain(p.amount)]);
  const seen = own.filter(isSeen);
  const packs = seen.filter((p) => p.section === 'packages');
  const inSections = seen.filter((p) => p.section !== 'packages');
  const kept = has('equalRows') ? [...inSections.filter((p) => !isMerged(p)), ...uniqueBy(inSections.filter(isMerged), key)] : inSections;
  const packsPaid = has('equalRows') ? total(uniqueBy(packageLines(input), (r) => [r.guest, plain(r.total), plain(r.outside), plain(r.inside)]).map((r) => r.inside)) : amounts(packs);
  // Payments that are no money in the drawer are taken off at their full amount, also when their row was merged with another.
  const notHere = own.filter((p) => !IN_DRAWER(has).includes(p.pay_type) && (p.section || !has('removedToo') || ['charge_to_account', 'from_deposit'].includes(p.pay_type)));
  const expected = pieces(shift.opening_counts).add(amounts(kept)).add(packsPaid).sub(amounts(notHere)).add(total(input.deposits)).add(total(input.account_collections)).sub(total(input.refunds));
  const slips = has('cashApart') ? figure(shift.card_slips_amount).add(has('chequeAmount') ? 0 : figure(shift.checks_amount)) : ZERO;
  return { expected, counted: pieces(shift.closing_counts).add(slips).add(has('chequeAmount') ? figure(shift.number_of_checks) : 0) };
}

const packageLines = ({ shift, bookings, payments }) => {
  const on = (line, isInside) => amounts(payments.filter((p) => p.for_line === line.line && (p.shift === shift.id) === isInside));
  return bookings.flatMap((b) => [...(b.packages ?? []), ...(b.other_charges ?? [])].map((line) => ({ guest: b.guest, total: line.total, outside: on(line, false), inside: on(line, true) })));
};

const rangeOf = ({ from_shift: a, to_shift: b, shifts }) => {
  const isIn = (id) => id >= Math.min(a, b) && id <= Math.max(a, b);
  return { isIn, low: Math.min(a, b), high: Math.max(a, b), known: shifts.filter((s) => isIn(s.id)) };
};
const isDuring = (date, { from, to }) => date >= from && date <= to;

/** period: { from, to }, the days of the shifts. How often the discount of each night with this mark counts. */
function nightDiscounts(input, has, mark, period, valueOf) {
  const { isIn } = rangeOf(input);
  const nights = input.bookings.flatMap((b) => b.room_nights ?? []).filter((line) => line[mark]);
  return total(nights.map((line) => {
    const paid = input.payments.filter((p) => p.for_line === line.line && isIn(p.shift)).length;
    const isCounted = has('discountByNight') ? paid > 0 : isDuring(line.date, period);
    return isCounted ? valueOf(line).mul(has('oncePerNight') ? Math.max(1, paid) : 1) : ZERO;
  }));
}

const seniorValue = (has) => (line) => {
  const before = figure(line.original_rate);
  const notPaid = has('discountNotPaid') ? figure(line.rate_charged).sub(figure(line.amount_paid_so_far)) : ZERO;
  return notPaid.add(has('vatApart') ? before.sub(figure(line.rate_charged)) : underLaw(before).discount);
};
const promoValue = (line) => figure(line.original_rate).sub(figure(line.rate_charged));

function summaryCash(input, has) {
  const { isIn, known } = rangeOf(input);
  const ofShifts = (rows) => amounts(rows.filter((row) => isIn(row.shift)));
  const cash = paymentsWithLines(input).filter((p) => isIn(p.shift) && p.pay_type === 'cash' && (p.section || !has('removedToo')));
  const packs = cash.filter((p) => p.section === 'packages');
  const kept = has('equalRows') ? uniqueBy(packs, (p) => [p.guest, plain(p.amount)]) : packs;
  const counted = has('countNotMoney') ? total(known.map((s) => s.overage)).sub(total(known.map((s) => s.deficit))) : ZERO;
  return amounts(cash.filter((p) => p.section !== 'packages')).add(amounts(kept)).add(ofShifts(input.deposits)).sub(ofShifts(input.refunds)).add(counted).add(has('accountsToo') ? 0 : ofShifts(input.account_collections));
}

/** The books have the cash of each day less what was given back, and what was over at the count. */
function entryCash(input, has, { from, to, shifts }) {
  const { low, high, known } = rangeOf(input);
  if (has('missingShift') && known.length < high - low + 1) return ZERO;
  if (has('cashReceived')) return total(known.map((s) => pieces(s.closing_counts)));
  const days = new Map();
  for (const shift of shifts.filter((s) => isDuring(s.date, { from, to }))) {
    const own = (rows) => rows.filter((row) => row.shift === shift.id);
    const cash = amounts([...own(input.payments).filter((p) => p.pay_type === 'cash'), ...own(input.deposits), ...own(input.account_collections)]).sub(amounts(own(input.refunds)));
    const over = shift.closing_counts ? pieces(shift.closing_counts).sub(pieces(shift.opening_counts)).sub(cash) : ZERO;
    const day = days.get(shift.date) ?? { cash: ZERO, over: ZERO };
    days.set(shift.date, { cash: day.cash.add(cash), over: day.over.add(over) });
  }
  return total([...days.values()].flatMap((day) => [day.cash, day.over]).map((one) => most(one, ZERO)));
}

// Reports over a period. nights: [{ room, price, date, status, left }], leavers: bookings whose guest left.

const nextIsFirst = (day) => new Date(Date.parse(`${day}T00:00:00Z`) + 86400000).toISOString().slice(8, 10) === '01';

function revenueModel({ nights, from, to }, has) {
  if (has('monthEnd') && nextIsFirst(to)) return 'blank';
  const counted = nights.filter((night) => (night.status === 'settled' || !has('unsettledToo')) && isDuring(has('revenueByNight') ? night.left : night.date, { from, to }));
  const rooms = new Map();
  for (const { room, price } of counted) rooms.set(room, [...(rooms.get(room) ?? []), price]);
  return [...rooms].map(([room, prices]) => [room, prices.length, total(prices)]).sort();
}

/**
 * Which figures of a booking can be worked out. The facts have its rooms only: when more was paid than those come to, there were other charges.
 * They have the amount of a discount and not what it was taken from, or how many of the guests were seniors.
 */
export function hasAllFacts(booking) {
  const paid = figure(booking.total_paid).cmp(total(booking.room_nights.map((night) => night.night_total))) <= 0;
  const [senior, discount] = [!isAbove(booking.senior_pwd_discount), !isAbove(booking.discount)];
  return { paid, senior, discount, vat: paid && senior && discount };
}

const vatIn = (price) => cents(figure(price).sub(figure(price).div('1.12')));

function salesModel(input, has) {
  const isLeft = (b) => b.status !== 'open' && b.checked_out && isDuring(dateOf(b.checked_out), { from: input.from_date, to: input.to_date });
  const listed = input.bookings.filter((b) => isLeft(b) && (b.status === 'settled' || !has('unsettledToo')) && (!has('everyBooking') || (isAbove(b.number_of_payments) && isAbove(b.number_of_room_nights))));
  return listed.map((b) => {
    const known = hasAllFacts(b);
    const only = (isKnown, value) => (isKnown || has('factsMissing') ? figure(value) : null);
    return {
      booking: b.booking, days: figure(b.room_nights.length).mul(has('daysAreNights') ? figure(b.number_of_payments) : 1), paid: only(known.paid, b.total_paid),
      vat: only(known.vat, has('vatOfSale') || !known.vat ? b.vat : total(b.room_nights.map((night) => vatIn(night.night_total)))),
      senior: only(known.senior, b.senior_pwd_discount), discount: only(known.discount, b.discount),
    };
  });
}

const LISTED = ['unsettledToo', 'everyBooking'];

/** Without the figure of one booking there is no total, and that alone is the reason. */
const salesTotal = (name, others = []) => [['factsMissing', ...LISTED, ...others], (input, has) => {
  const isUnknown = salesModel(input, () => false).some((row) => row[name] === null);
  if (isUnknown) return has('factsMissing') ? ZERO : null;
  return total(salesModel(input, has).map((row) => row[name]));
}];

/** For each calculation and field: the faults that can be behind a difference, and the figure with some of them on. */
export const CAUSES = {
  hotel_room_senior_rate: {
    rate_after_discount: [['better'], ({ nights }, has) => nights.map((night) => seniorNight(night, has).rate)],
    night_totals: [['better', 'lawExtras'], ({ nights }, has) => nights.map((night) => seniorNight(night, has).all)],
    rooms_total: [['better', 'lawExtras'], ({ nights }, has) => total(nights.map((night) => seniorNight(night, has).all))],
  },
  hotel_room_general_discount: {
    rate_after_discount: [['better', 'floor'], (input, has) => promoNight(input, has).after],
    discount_given: [['better', 'floor', 'vatApart'], (input, has) => promoNight(input, has).given],
    night_total: [['better', 'floor', 'lawExtras'], (input, has) => promoNight(input, has).all],
  },
  hotel_amenity_discount: {
    price_after_discount: [['lastDiscount', 'floor'], (input, has) => discountedItem(input, has, dec(1))],
    line_total: [['lastDiscount', 'floor', 'amountPerCharge', 'roundedOnce', 'qtyAboveZero'], (input, has) => discountedItem(input, has, figure(input.quantity))],
  },
  hotel_other_charges: {
    charge_totals: [['twoDecimals', 'qtyAboveZero'], ({ charges }, has) => othersTaken(charges, has).length],
    charges_total: [['twoDecimals', 'qtyAboveZero'], ({ charges }, has) => othersTotal(charges, has)],
  },
  hotel_bill_screen: {
    discount: screen((bill) => bill.discount, OF_DISCOUNT),
    senior_pwd_discount: screen((bill) => bill.senior, [...OF_SENIOR, 'noGuests', 'seniorAtOnce']),
    balance: screen((bill) => lessAll(bill).sub(bill.isTwice ? bill.discount : 0).sub(bill.paid), [...OF_BILL, 'noGuests', 'seniorAtOnce', 'discountOnce']),
  },
  hotel_bill_saved: {
    discount: saved((bill) => bill.discount, [...OF_DISCOUNT, 'rounding']),
    vat: saved((bill) => bill.tax, ['discountKind', 'notOnDeduction', 'floor', 'better', 'lawCovers', 'tooManySeniors', 'perCharge', 'vatOfSenior', 'rounding']),
    senior_pwd_discount: saved((bill) => bill.senior, [...OF_SENIOR, 'discountKind', 'floor', 'rounding']),
    final_charge: saved((bill) => lessAll(bill), [...OF_BILL, 'rounding']),
    folio_balance: saved((bill, has) => lessAll(bill).add(has('afterDiscounts') ? bill.discount : 0).sub(bill.paid), [...OF_BILL, 'rounding', 'afterDiscounts']),
    settle_allowed: saved(mayLeave, ['afterDiscounts', 'wholeBill', 'settleRule']),
  },
  hotel_open_balance: {
    total_charge: open(listed, ['afterDiscounts', 'wholeBill']),
    balance: open((bill, has) => listed(bill, has).sub(bill.paid), ['afterDiscounts', 'wholeBill']),
    check_out_allowed: open(mayLeave, ['afterDiscounts', 'wholeBill', 'settleRule']),
  },
  hotel_deposit_balance: {
    remaining_deposit: [['depositOnce', 'refundIsNotDeposit'], (input, has) => depositModel(input, has).remaining],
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
    other_charges: [['twoDecimals'], (input, has) => contractModel(input, has).others],
    total: [['twoDecimals', 'contractWhole'], (input, has) => contractModel(input, has).all],
    paid: [['contractWhole'], (input, has) => contractModel(input, has).paid],
    balance: [['twoDecimals'], (input, has) => contractModel(input, has).others],
    paid_per_reference: [['contractWhole', 'paymentsOneByOne', 'nothingIsNoEntry'], (input, has) => contractModel(input, has).rows],
  },
  hotel_shift_close: Object.fromEntries(Object.entries({ expected_on_hand: 'expected', actual_count: 'counted', overage: 'over', deficit: 'short' }).map(([field, name]) => [
    field, [['cashApart'], (input, has) => drawerModel(input, has)[name]],
  ])),
  hotel_daily_cash_report: {
    running_total: [['cashApart', 'equalRows', 'afterMidnight', 'removedToo'], (input, has) => dayModel(input, has).expected],
    closing_total: [['cashApart', 'chequeAmount'], (input, has) => dayModel(input, has).counted],
    deficit_or_overage: [['cashApart', 'equalRows', 'afterMidnight', 'removedToo', 'chequeAmount'], (input, has) => dayModel(input, has).expected.sub(dayModel(input, has).counted)],
  },
  hotel_cash_summary_report: {
    room_senior_discount: [['oncePerNight', 'vatApart', 'discountByNight'], (input, has, period) => nightDiscounts(input, has, 'senior_or_pwd', period, seniorValue(has))],
    room_general_discount: [['oncePerNight', 'discountByNight'], (input, has, period) => nightDiscounts(input, has, 'general_discount', period, promoValue)],
    total_cash: [['countNotMoney', 'accountsToo', 'equalRows', 'removedToo'], summaryCash],
  },
  hotel_accounting_entries_report: {
    cash_on_hand: [['cashReceived', 'missingShift'], entryCash],
    senior_discount: [['vatApart', 'discountNotPaid', 'discountByNight'], (input, has, period) => nightDiscounts(input, has, 'senior_or_pwd', period, seniorValue(has))],
  },
  hotel_room_revenue_report: {
    rooms: [['revenueByNight', 'unsettledToo', 'monthEnd'], (input, has, facts) => revenueModel(facts, has)],
    total_revenue: [['revenueByNight', 'unsettledToo', 'monthEnd'], (input, has, facts) => { const rows = revenueModel(facts, has); return rows === 'blank' ? rows : total(rows.map((row) => row[2])); }],
  },
  hotel_sales_by_transaction_report: {
    rows: [['factsMissing', ...LISTED, 'daysAreNights', 'vatOfSale'], salesModel],
    total_paid: salesTotal('paid'), total_vat: salesTotal('vat', ['vatOfSale']), total_senior_pwd_discount: salesTotal('senior'), total_discount: salesTotal('discount'),
  },
};

/** { field: reasonId } for one calculation. `more` is what the facts leave out, such as the days of the shifts. */
export function whyOf(calc, input, more) {
  return Object.fromEntries(Object.entries(CAUSES[calc]).map(([field, [faults, model]]) => [field, together(causesOf((has) => model(input, has, more), faults), faults)]).filter(([, id]) => id));
}

/** With all the faults, and with none. A test holds the difference of these against that of the two real answers. */
export const bothEnds = (calc, field, input, more) => {
  const [faults, model] = CAUSES[calc][field];
  return { earlier: model(input, (id) => faults.includes(id), more), suite: model(input, () => false, more) };
};

/** Every set of two or three causes that one field can have. */
export function setsOfCauses(groups) {
  const sets = new Set();
  for (const ids of groups) {
    ids.forEach((a, i) => ids.slice(i + 1).forEach((b, j) => {
      sets.add([a, b].join('+'));
      ids.slice(i + j + 2).forEach((c) => sets.add([a, b, c].join('+')));
    }));
  }
  return [...sets];
}
