// The models of the causes for shifts and the books: see hotel-causes.mjs.
import { dec } from '../../engine/decimal.mjs';
import { figure, isAbove, isBelow } from './hotel-desk.mjs';
import { dateOf } from './hotel-answer.mjs';
import { netInBinary } from '../earlier/hotel-rounding.mjs';
import { ZERO, cents, freeOf, roughly, total, most, uniqueBy, plain, amounts, isDuring, underLaw } from './hotel-causes-figures.mjs';

export const pieces = (counts) => total(Object.entries(counts ?? {}).map(([value, many]) => dec(value).mul(figure(many))));
export const IN_DRAWER = (has) => (has('cashApart') ? ['cash', 'credit_card', 'check'] : ['cash']);

export const drawerModel = (input, has) => {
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

/** Payments with the ones that look the same taken for one, as the earlier report did it for all but the halls. */
const isMerged = (p) => p.section && p.section !== 'halls';
const mergeKey = (p) => (p.section === 'rooms' ? ['room', p.line.room, p.line.date, plain(p.line.rate_charged), p.guest, dateOf(p.paid_at), plain(p.amount)] : ['item', p.line.item, plain(p.line.price_after_discount), plain(p.amount)]);
const mergedPackages = (input) => total(uniqueBy(packageLines(input), (r) => [r.guest, plain(r.total), plain(r.outside), plain(r.inside)]).map((r) => r.inside));

export function dayModel(input, has) {
  const { shift } = input;
  const all = paymentsWithLines(input);
  const own = all.filter((p) => p.shift === shift.id);
  const isSeen = (p) => {
    if (!p.section) return !has('removedToo');
    if (p.section !== 'rooms' || !has('afterMidnight')) return true;
    return p.line.date > dateOf(p.paid_at) ? dateOf(p.paid_at) === shift.date : p.line.date <= input.report_printed_on;
  };
  const canMerge = (p) => isMerged(p) && !(p.section === 'rooms' && p.line.date > dateOf(p.paid_at));
  const seen = own.filter(isSeen);
  const packs = seen.filter((p) => p.section === 'packages');
  const inSections = seen.filter((p) => p.section !== 'packages');
  const kept = has('equalRows') ? [...inSections.filter((p) => !canMerge(p)), ...uniqueBy(inSections.filter(canMerge), mergeKey)] : inSections;
  const packsPaid = has('equalRows') ? mergedPackages(input) : amounts(packs);
  // Payments that are no money in the drawer are taken off at their full amount, also when their row was merged with another.
  const notHere = own.filter((p) => !IN_DRAWER(has).includes(p.pay_type) && (p.section || !has('removedToo') || ['charge_to_account', 'from_deposit'].includes(p.pay_type)));
  const expected = pieces(shift.opening_counts).add(amounts(kept)).add(packsPaid).sub(amounts(notHere)).add(total(input.deposits)).add(total(input.account_collections)).sub(total(input.refunds));
  const slips = has('cashApart') ? figure(shift.card_slips_amount).add(has('chequeAmount') ? 0 : figure(shift.checks_amount)) : ZERO;
  return { expected, counted: pieces(shift.closing_counts).add(slips).add(has('chequeAmount') ? figure(shift.number_of_checks) : 0) };
}

/** The charges of the day in the suite, and what was paid in the shift in the earlier report. */
export function daySales(input, has, { shifts }) {
  const { shift, bookings } = input;
  if (!has('salesByDay')) return total(chargesOf(bookings, input.payments, shifts).filter((one) => one.date === shift.date).map((one) => one.price));
  const own = paymentsWithLines(input).filter((p) => p.shift === shift.id);
  const seen = own.filter((p) => (p.section || !has('removedToo')) && !(p.section === 'rooms' && has('afterMidnight') && p.line.date > input.report_printed_on));
  if (!has('equalRows')) return amounts(seen);
  const rest = seen.filter((p) => p.section !== 'packages');
  return amounts([...rest.filter((p) => !isMerged(p)), ...uniqueBy(rest.filter(isMerged), mergeKey)]).add(mergedPackages(input));
}

/** What was charged to an account in the shift: a row for each time, or one for each guest. */
export function creditRows({ shift, bookings, payments }, has) {
  const guests = new Map(bookings.map((b) => [b.booking, b.guest]));
  const rows = payments.filter((p) => p.shift === shift.id && p.pay_type === 'charge_to_account' && (has('creditOneByOne') || isAbove(p.amount))).map((p) => ({ guest: guests.get(p.booking) ?? '', amount: figure(p.amount) }));
  if (!has('creditOneByOne')) return rows;
  return [...new Set(rows.map((row) => row.guest))].map((guest) => ({ guest, amount: amounts(rows.filter((row) => row.guest === guest)) }));
}

const UNDATED = ['amenities', 'packages', 'other_charges'];

/** Every charge with its day: { kind, date, price }, for a room { full, isLaw } too, and for a deduction `free`, the part without VAT. A charge without a date is on the bill from its first payment, or from the first shift. */
function chargesOf(bookings, payments, shifts) {
  const firstShift = (line) => payments.filter((p) => p.for_line === line.line).map((p) => p.shift).sort((a, b) => a - b)[0] ?? shifts[0]?.id;
  return bookings.flatMap((b) => withFree([
    ...b.room_nights.flatMap((night) => [
      { kind: 'room', date: night.date, full: figure(night.original_rate), price: night.senior_or_pwd ? underLaw(night.original_rate).due : figure(night.rate_charged), isLaw: night.senior_or_pwd },
      ...(isAbove(night.extras) ? [{ kind: 'bed', date: night.date, price: figure(night.extras) }] : []),
    ]),
    ...b.function_rooms.map((hall) => ({ kind: 'hall', date: hall.date, price: figure(hall.total) })),
    ...UNDATED.flatMap((name) => (b[name] ?? []).map((line) => ({ kind: name === 'amenities' ? 'item' : 'hall', shift: firstShift(line), price: figure(line.total) })))
      .sort((a, b) => a.shift - b.shift).map((one) => ({ ...one, date: shifts.find((s) => s.id === one.shift)?.date })),
  ]));
}

/** A deduction is taken from what was charged before it. */
function withFree(charges) {
  const before = [];
  return charges.map((one) => {
    if (isBelow(one.price)) return { ...one, free: cents(freeOf(one.price, before)) };
    before.push(one.isLaw ? { free: one.price, taxed: ZERO } : { free: ZERO, taxed: one.price });
    return one;
  });
}

const packageLines = ({ shift, bookings, payments }) => {
  const on = (line, isInside) => amounts(payments.filter((p) => p.for_line === line.line && (p.shift === shift.id) === isInside));
  return bookings.flatMap((b) => [...(b.packages ?? []), ...(b.other_charges ?? [])].map((line) => ({ guest: b.guest, total: line.total, outside: on(line, false), inside: on(line, true) })));
};

const rangeOf = ({ from_shift: a, to_shift: b, shifts }) => {
  const isIn = (id) => id >= Math.min(a, b) && id <= Math.max(a, b);
  return { isIn, low: Math.min(a, b), high: Math.max(a, b), known: shifts.filter((s) => isIn(s.id)) };
};

/** period: { from, to }, the days of the shifts. How often the discount of each night with this mark counts. */
export function nightDiscounts(input, has, mark, period, valueOf) {
  const { isIn } = rangeOf(input);
  const nights = input.bookings.flatMap((b) => b.room_nights ?? []).filter((line) => line[mark]);
  return total(nights.map((line) => {
    const paid = input.payments.filter((p) => p.for_line === line.line && isIn(p.shift)).length;
    const isCounted = has('discountByNight') ? paid > 0 : isDuring(line.date, period);
    return isCounted ? valueOf(line).mul(has('oncePerNight') ? Math.max(1, paid) : 1) : ZERO;
  }));
}

export const seniorValue = (has) => (line) => {
  const before = figure(line.original_rate);
  const notPaid = has('discountNotPaid') ? figure(line.rate_charged).sub(figure(line.amount_paid_so_far)) : ZERO;
  return notPaid.add(has('vatApart') ? before.sub(figure(line.rate_charged)) : underLaw(before).discount);
};
export const promoValue = (line) => figure(line.original_rate).sub(figure(line.rate_charged));

export function summaryCash(input, has) {
  const { isIn, known } = rangeOf(input);
  const ofShifts = (rows) => amounts(rows.filter((row) => isIn(row.shift)));
  const cash = paymentsWithLines(input).filter((p) => isIn(p.shift) && p.pay_type === 'cash' && (p.section || !has('removedToo')));
  const packs = cash.filter((p) => p.section === 'packages');
  const kept = has('equalRows') ? uniqueBy(packs, (p) => [p.guest, plain(p.amount)]) : packs;
  const counted = has('countNotMoney') ? total(known.map((s) => s.overage)).sub(total(known.map((s) => s.deficit))) : ZERO;
  return amounts(cash.filter((p) => p.section !== 'packages')).add(amounts(kept)).add(ofShifts(input.deposits)).sub(ofShifts(input.refunds)).add(counted).add(has('accountsToo') ? 0 : ofShifts(input.account_collections));
}

/** What came in as cash in each shift, less what was given back, and what was over at the count: { id, date, cash, over }. */
const cashOfShifts = (input, shifts) => shifts.map((shift) => {
  const own = (rows) => rows.filter((row) => row.shift === shift.id);
  const cash = amounts([...own(input.payments).filter((p) => p.pay_type === 'cash'), ...own(input.deposits), ...own(input.account_collections)]).sub(amounts(own(input.refunds)));
  return { id: shift.id, date: shift.date, cash, over: shift.closing_counts ? pieces(shift.closing_counts).sub(pieces(shift.opening_counts)).sub(cash) : ZERO };
});

/** The books have one entry a day. */
const sumByDay = (rows, name) => [...new Set(rows.map((row) => row.date))].map((date) => total(rows.filter((row) => row.date === date).map((row) => row[name])));
const sumAboveZero = (values) => total(values.map((one) => most(one, ZERO)));

export function entryCash(input, has, { from, to, shifts }) {
  const { low, high, known } = rangeOf(input);
  if (has('missingShift') && known.length < high - low + 1) return ZERO;
  if (has('cashReceived')) return total(known.map((s) => pieces(s.closing_counts)));
  const rows = cashOfShifts(input, shifts.filter((s) => isDuring(s.date, { from, to })));
  return sumAboveZero([...sumByDay(rows, 'cash'), ...sumByDay(rows, 'over')]);
}

/** The cash found over or short: by shift, or by day in the books. name: overage or deficit. */
export const foundAtCount = (name, isInBooks) => [['countedAgain'], (input, has, { from, to, shifts }) => {
  const { isIn, known } = rangeOf(input);
  if (has('countedAgain')) return total(known.map((s) => s[name]));
  const rows = cashOfShifts(input, shifts.filter((s) => (isInBooks ? isDuring(s.date, { from, to }) : isIn(s.id))));
  const found = isInBooks ? sumByDay(rows, 'over') : rows.map((row) => row.over);
  return sumAboveZero(found.map((over) => (name === 'overage' ? over : over.neg())));
}];

const paidDuring = ({ payments }, { from, to, shifts }, types) => {
  const inPeriod = new Set(shifts.filter((s) => isDuring(s.date, { from, to })).map((s) => s.id));
  return amounts(payments.filter((p) => inPeriod.has(p.shift) && types.includes(p.pay_type)));
};

export const slipsModel = (input, has, facts) => (has('slipsReceived')
  ? total(rangeOf(input).known.flatMap((s) => [s.card_slips_amount, s.number_of_checks])) : paidDuring(input, facts, ['credit_card', 'check']));

export const creditModel = (input, has, facts) => (has('creditOfDay')
  ? amounts(input.payments.filter((p) => rangeOf(input).isIn(p.shift) && p.pay_type === 'charge_to_account')) : paidDuring(input, facts, ['charge_to_account']));

/** The earlier way rounds the income, after a division in floating point, and the suite rounds the VAT. They differ at half a centavo only. */
const roughNet = (gross) => roughly(gross.div('1.12'), netInBinary(gross));
const netOfVat = (gross) => gross.sub(cents(gross.sub(gross.div('1.12'))));

// Income and its VAT come from parts: { into: room or hall, gross, isFree }, isFree for a night without VAT, or isNet for an amount that never had any.

const itemsInto = (has) => (has('itemsApart') ? 'room' : 'hall');
const roomPart = (price, isLaw, has) => ({ into: 'room', gross: figure(price), isFree: isLaw && !has('vatOfSenior') });

/** The earlier entry has the nights that got a payment, the deposits taken and the payments for the rest. */
function partsPaid(input, has, isIn) {
  const own = paymentsWithLines(input).filter((p) => p.section && isIn(p.shift));
  const ofRooms = own.filter((p) => p.section === 'rooms');
  const fromDeposit = (p) => p.pay_type === 'from_deposit';
  const nights = uniqueBy(ofRooms.map((p) => p.line), (line) => line.line);
  return [
    ...nights.map((night) => roomPart(night.senior_or_pwd || has('priceAgreed') ? night.original_rate : night.rate_charged, night.senior_or_pwd, has)),
    ...(has('extraBedsToo') ? [] : nights.map((night) => ({ into: 'room', gross: figure(night.extras) }))),
    ...own.filter((p) => p.section === 'amenities' && !fromDeposit(p)).map((p) => ({ into: itemsInto(has), gross: figure(p.amount) })),
    ...own.filter((p) => ['halls', 'packages'].includes(p.section)).map((p) => ({ into: 'hall', gross: figure(p.amount) })),
    ...ofRooms.filter(fromDeposit).map((p) => ({ into: 'room', gross: figure(p.amount).neg() })),
    ...input.deposits.filter((d) => isIn(d.shift)).map((d) => ({ into: 'room', gross: figure(d.amount) })),
  ];
}

/** The suite has every charge of the days. A night by law is entered at its price before the discount, which is entered apart. */
function partsCharged(input, has, { from, to, shifts }) {
  const charges = chargesOf(input.bookings, input.payments, shifts).filter((one) => isDuring(one.date, { from, to }) && !(one.kind === 'bed' && has('extraBedsToo')));
  return charges.flatMap((one) => {
    if (one.kind === 'room') return roomPart(one.isLaw || has('priceAgreed') ? one.full : one.price, one.isLaw, has);
    const into = { bed: 'room', hall: 'hall', item: itemsInto(has) }[one.kind];
    const free = has('vatOfDeduction') ? ZERO : one.free ?? ZERO;
    return [{ into, gross: one.price.sub(free) }, ...(free.isZero() ? [] : [{ into, gross: free, isNet: true }])];
  });
}

/** What is entered as income and as VAT: { room, hall, vat }. */
function incomeModel(input, has, facts) {
  const parts = has('incomeByCharge') ? partsPaid(input, has, rangeOf(input).isIn) : partsCharged(input, has, facts);
  const netOf = (gross, isFree) => (has('halfCentavo') ? roughNet(gross) : isFree ? cents(gross.div('1.12')) : netOfVat(gross));
  const net = (own) => (has('taxEach') ? netOf(total(own.map((one) => one.gross))) : total(own.map((one) => netOf(one.gross, one.isFree))));
  const incomeOf = (into) => {
    const own = parts.filter((one) => one.into === into && !one.isNet);
    const taxed = own.filter((one) => !one.isFree);
    const without = total(parts.filter((one) => one.into === into && one.isNet).map((one) => one.gross));
    return { income: net(own).add(without), vat: total(taxed.map((one) => one.gross)).sub(net(taxed)) };
  };
  const [room, hall] = [incomeOf('room'), incomeOf('hall')];
  return { room: room.income, hall: hall.income, vat: room.vat.add(hall.vat) };
}

export const OF_INCOME = ['incomeByCharge', 'itemsApart', 'priceAgreed', 'extraBedsToo', 'taxEach', 'halfCentavo'];
export const income = (name, faults) => [faults, (input, has, facts) => incomeModel(input, has, facts)[name]];
/** Where the items stand changes only how the VAT of a total is rounded. */
export const vatOfIncome = (faults) => [faults, (input, has, facts) => incomeModel(input, (id) => has(id === 'itemsApart' ? 'taxEach' : id), facts).vat];
