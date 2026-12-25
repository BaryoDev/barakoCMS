// Each calculation of the hotel, done twice from the same facts: by the earlier method, and by the suite's own commands and reports in a small
// hotel made for it. `why` names the reason for each field that can differ.
import { dec } from '../../engine/decimal.mjs';
import { customerStatement, eventContract, registrationCard, roomRevenue, salesByBooking, salesByKind, shiftReport, agentCommission, discountRegister } from '../../parts/hotel/reports.mjs';
import { sumOf } from '../../parts/hotel/commands/common.mjs';
import { moneyBy } from '../../parts/hotel/commands/money.mjs';
import { addDays } from '../../shell/dates.mjs';
import * as before from '../earlier/hotel.mjs';
import { Desk, attempt, figure, hasFigureOutOfBounds, isAbove, isBelow, number, sizeOf } from './hotel-desk.mjs';
import { accountingEntriesReport, cashSummaryReport, dailyCashReport, daysOf } from './hotel-shifts.mjs';
import { compared, count, dateOf, differing, money, timeOf } from './hotel-answer.mjs';
import { knownFacts, whyOf } from './hotel-causes.mjs';

export { HOTEL_REASONS } from './hotel-reasons.mjs';

const yes = (value) => (value ? 'yes' : 'no');
const beds = (night) => ({ beds: night.extra_beds, bedPrice: night.extra_bed_price, breakfastPrice: night.extra_breakfast_price });

// Rooms and discounts

/** One booking with a room for each night. More breakfasts than beds are refused, and then the clerk writes as many as there are beds. */
async function bookNights(nights, priceOf) {
  const desk = await Desk.open();
  if (nights.length === 0) return { desk, booking: null, rooms: [] };
  const made = [];
  for (const night of nights) {
    const wanted = { price: priceOf(night), ...beds(night) };
    const isRefused = !(await attempt(() => tryNight({ ...wanted, breakfasts: night.extra_breakfasts })));
    made.push({ ...wanted, breakfasts: isRefused ? night.extra_beds : night.extra_breakfasts });
  }
  return { desk, ...await desk.book(made) };
}

const tryNight = async (night) => (await Desk.open()).book([night]);

/** Without a night there is no booking, so there is nothing on a card. */
const NOTHING = { each: [], all: money(0) };

/** The total of each room as the registration card shows it, and of all of them. */
async function cardTotals(desk, booking, rooms) {
  if (!booking) return NOTHING;
  const card = await registrationCard(desk.store, { booking }, desk.ctx);
  return { each: rooms.map(({ room }) => money(card.rooms.find((row) => row.room === room).total)), all: money(card.total) };
}

async function roomNights(input) {
  const { desk, booking, rooms } = await bookNights(input.nights, (night) => night.rate_charged);
  const { lines } = booking ? await desk.bill(booking) : { lines: [] };
  const totals = await cardTotals(desk, booking, rooms);
  const breakfasts = rooms.map(({ room }) => count(lines.find((line) => line.Kind === 'ExtraBreakfast' && line.Room === room)?.Qty ?? 0));
  return compared(before.roomNights(input), { night_totals: totals.each, breakfasts_charged: breakfasts, rooms_total: totals.all }, {});
}

/** The size of the promo a night already has is not among the facts, so it is on the bill as a promo of nothing. */
const PROMO_OF_UNKNOWN_SIZE = { amount: '0' };

async function roomSeniorRate(input) {
  const { desk, booking, rooms } = await bookNights(input.nights, (night) => night.rate);
  if (!booking) return compared(before.roomSeniorRate(input), { rate_after_discount: [], night_totals: NOTHING.each, rooms_total: NOTHING.all }, {});
  const first = await desk.roomLines(booking, rooms);
  const withPromo = first.filter((line, i) => input.nights[i].general_discount_already);
  if (withPromo.length > 0) await desk.promo(booking, { ...PROMO_OF_UNKNOWN_SIZE, lines: withPromo.map((line) => line.id) });
  const { lines } = await desk.bill(booking);
  const asked = lines.filter((line) => rooms.some(({ room }, i) => room === line.Room && input.nights[i].senior_or_pwd));
  if (asked.length > 0) await desk.senior(booking, { lines: asked.map((line) => line.id) });

  const totals = await cardTotals(desk, booking, rooms);
  const suite = { rate_after_discount: (await desk.roomLines(booking, rooms)).map((line) => money(line.LineTotal)), night_totals: totals.each, rooms_total: totals.all };
  return compared(before.roomSeniorRate(input), suite, whyOf('hotel_room_senior_rate', input));
}

async function roomGeneralDiscount(input) {
  const { desk, booking, rooms } = await bookNights([input], (night) => night.rate);
  if (input.senior_discount_already) await desk.senior(booking);
  const size = sizeOf(input.discount);
  const [line] = await desk.roomLines(booking, rooms);
  // Refused when the discount the room already has is the better one.
  if (size) await attempt(() => desk.promo(booking, { ...size, lines: [line.id] }));

  const [after] = await desk.roomLines(booking, rooms);
  const given = (await discountRegister(desk.store, { from: desk.day, to: desk.day })).rows.find((row) => row.id === after.id);
  const suite = { rate_after_discount: money(after.LineTotal), discount_given: money(given?.discount ?? after.OtherDiscount), night_total: (await cardTotals(desk, booking, rooms)).all };
  return compared(before.roomGeneralDiscount(input), suite, whyOf('hotel_room_general_discount', input));
}

/** The line that stands for this charge now. A discount puts a new line in place of the old one. */
const standing = async (desk, booking) => (await desk.bill(booking)).lines.find((line) => line.Kind === 'Item' && line.canChange);

async function discountedItem({ unit_price, discounts_in_order }, qty) {
  const desk = await Desk.open();
  const { booking } = await desk.book([]);
  await desk.charge(booking, { kind: 'Item', name: 'Sample item', price: unit_price, qty });
  for (const size of discounts_in_order.map(sizeOf).filter(Boolean)) {
    const line = await standing(desk, booking);
    // Refused when the charge already has this very discount.
    await attempt(() => desk.promo(booking, { ...size, lines: [line.id] }));
  }
  return standing(desk, booking);
}

async function amenityDiscount(input) {
  const [one, all] = [await discountedItem(input, 1), isAbove(input.quantity) ? await discountedItem(input, number(input.quantity)) : null];
  // A price below zero is no item for the suite.
  if (!one) return compared(before.amenityDiscount(input), {}, { all: 'notTaken' });
  return compared(before.amenityDiscount(input), { price_after_discount: money(one.LineTotal), line_total: all && money(all.LineTotal) }, whyOf('hotel_amenity_discount', input));
}

// Packages and other charges

async function packageTotals(input) {
  const desk = await Desk.open();
  const { booking } = await desk.book([]);
  const totals = [];
  for (const pack of input.packages) totals.push(money((await desk.package(booking, { price: pack.price, guests: pack.extra_guests, guestPrice: pack.price_per_extra_guest })).total));
  return compared(before.packageTotals(input), { package_totals: totals, packages_total: money((await desk.bill(booking)).totals.charges) }, {});
}

/** Gives the total of each charge, with null for one the suite refuses. */
async function addOthers(desk, booking, charges) {
  const totals = [];
  for (const { quantity, price } of charges) {
    const added = await attempt(() => desk.charge(booking, { price, qty: number(quantity) }));
    totals.push(added && money(added.total));
  }
  return totals;
}

async function otherCharges(input) {
  const desk = await Desk.open();
  const { booking } = await desk.book([]);
  const totals = await addOthers(desk, booking, input.charges);
  return compared(before.otherCharges(input), {
    charge_totals: totals.includes(null) ? null : totals, charges_total: money((await desk.bill(booking)).totals.charges),
  }, whyOf('hotel_other_charges', input));
}

// The bill

const IN_BILL = { function_rooms: null, amenities: 'Item', restaurant: 'Restaurant', packages: 'Package', other_charges: 'Other' };

/** The bill of these facts, with its discounts and payments, for a guest who is in the house. */
async function billOf({ charges, payments, whole_bill_discount, senior_or_pwd_ids, guests, vat_rate, senior_pwd_rate }) {
  const desk = await Desk.open({ vatRate: vat_rate, seniorRate: senior_pwd_rate });
  await desk.openShift();
  const [rooms, halls] = [charges.rooms ?? [], charges.function_rooms ?? []];
  // At least one guest has to be written down.
  const adults = Math.max(1, number(guests));
  const isRoom = (price) => !isBelow(price);
  const { booking } = await desk.book([...rooms.filter(isRoom).map((price) => ({ price })), ...halls.filter(isRoom).map((price) => ({ price, isHall: true }))], { adults, checkInNow: true });
  const rest = [...[...rooms, ...halls].filter((price) => !isRoom(price)).map((price) => ({ price })),
    ...Object.entries(IN_BILL).flatMap(([name, kind]) => (kind ? charges[name] ?? [] : []).map((price) => ({ kind, price })))];
  for (const charge of rest) await desk.charge(booking, charge);

  const size = sizeOf(whole_bill_discount);
  if (size) await promoOnBill(desk, booking, size);
  // Refused when no charge here takes this discount, or when there are more seniors than guests.
  if (isAbove(senior_or_pwd_ids)) await attempt(() => desk.senior(booking, { entitled: number(senior_or_pwd_ids), people: adults }));
  for (const amount of payments) await desk.payMade(booking, amount);
  return { desk, booking, totals: (await desk.bill(booking)).totals, mayLeave: await desk.allows('checkOut', { booking }) };
}

/** The suite has no discount on a bill as a whole. The percent goes on every charge, and the amount on the largest one, with what is left of it on the next. */
async function promoOnBill(desk, booking, { percent, amount }) {
  const open = async () => (await desk.bill(booking)).lines.filter((line) => line.Kind !== 'Deduction' && isAbove(line.LineTotal)).sort((a, b) => dec(b.LineTotal).cmp(a.LineTotal));
  const charges = await open();
  if (percent && charges.length > 0) await desk.promo(booking, { percent, lines: charges.map((line) => line.id) });
  let rest = dec(amount ?? 0);
  for (const line of amount ? await open() : []) {
    const part = rest.min(line.LineTotal);
    if (isAbove(part)) await desk.promo(booking, { percent, amount: part.toFixed(2), lines: [line.id] });
    rest = rest.sub(part);
  }
}

async function billScreen(input) {
  const { totals } = await billOf(input);
  return compared(before.billScreen(input), {
    total_charges: money(totals.gross), total_paid: money(totals.paid), discount: money(totals.otherDiscount), senior_pwd_discount: money(totals.statutoryDiscount), balance: money(totals.balance),
  }, whyOf('hotel_bill_screen', input));
}

async function billSaved(input) {
  const { totals, mayLeave } = await billOf(input);
  return compared(before.billSaved(input), {
    total_charges: money(totals.gross), discount: money(totals.otherDiscount), vat: money(totals.vat), senior_pwd_discount: money(totals.statutoryDiscount), final_charge: money(totals.charges),
    total_paid: money(totals.paid), folio_balance: money(totals.balance), settle_allowed: yes(mayLeave),
  }, whyOf('hotel_bill_saved', input));
}

async function openBalance(input) {
  const { totals, mayLeave } = await billOf(input);
  return compared(before.openBalance(input), {
    total_charge: money(totals.charges), amount_paid: money(totals.paid), balance: money(totals.balance), check_out_allowed: yes(mayLeave),
  }, whyOf('hotel_open_balance', input));
}

async function agentShare(input) {
  const desk = await Desk.open();
  const agent = await desk.add('agent', { Name: 'Sample agent', Percent: number(input.agent_percent), Amount: number(input.agent_amount) });
  await desk.book([{ price: input.total_charges }], { agent, checkInNow: true });
  const share = money((await agentCommission(desk.store, { from: desk.day, to: desk.day })).total);
  return compared(before.agentShare(input), { share_on_screen: share, share_saved: share }, whyOf('hotel_agent_share', input));
}

// Payments, deposits and accounts

const KIND_OF = { amenity: 'Item', other_charge: 'Other', package: 'Package' };

async function paymentSpread(input) {
  const desk = await Desk.open();
  await desk.openShift();
  const inRoom = input.lines.filter((line) => !KIND_OF[line.kind] && !isBelow(line.total));
  const { booking } = await desk.book(inRoom.map((line) => ({ price: line.total, isHall: line.kind === 'function_room' })));
  for (const amount of input.deposits) await desk.deposit(booking, amount);
  // What was used of the deposit before went for another charge, which it paid in full.
  for (const amount of input.earlier_payments_from_deposit.filter(isAbove)) {
    const { line } = await desk.charge(booking, { price: amount });
    if (!await attempt(() => desk.do('useDeposit', { booking, amount }))) await desk.do('voidCharge', { line, reason: 'Not paid' });
  }
  for (const line of input.lines.filter((one) => !inRoom.includes(one))) await desk.charge(booking, { kind: KIND_OF[line.kind], price: line.total });
  for (const line of input.lines) await desk.payMade(booking, line.already_paid);

  const { balance, depositHeld } = (await desk.bill(booking)).totals;
  const given = { payType: input.pay_type };
  const isCash = input.pay_type === 'cash';
  const paid = await attempt(() => desk.pay(booking, input.amount_paid, given)) ?? (isCash && await attempt(() => desk.pay(booking, balance, { ...given, tendered: input.amount_paid }))) ?? null;
  const outcome = paid ? { change: money(paid.change ?? 0) } : { deposit_available: money(depositHeld) };
  const earlier = before.paymentSpread(input);
  const refused = isAbove(input.amount_paid) ? 'noMoreThanBill' : 'nothingIsNoEntry';
  // Without more of the deposit used than there was, both find the same amount left of it.
  const accepted = earlier.accepted === 'no' ? 'depositEnough' : refused;
  const isSame = earlier.accepted === yes(paid);
  return compared(earlier, { accepted: yes(paid), amount_needed: money(balance), payment_per_line: null, paid_so_far_per_line: null, ...outcome }, {
    accepted, payment_per_line: 'perBill', paid_so_far_per_line: 'perBill', change: isSame ? 'changeOfTotal' : 'noChange', deposit_available: isSame ? 'depositEnough' : accepted,
  });
}

async function depositBalance(input) {
  const desk = await Desk.open();
  await desk.openShift();
  const { booking } = await desk.book([]);
  const does = {
    deposit: (amount) => desk.deposit(booking, amount),
    async payment_from_deposit(amount) {
      const { line } = await desk.charge(booking, { price: amount });
      if (!await attempt(() => desk.do('useDeposit', { booking, amount }))) await desk.do('voidCharge', { line, reason: 'Not paid' });
    },
    async refund_a_payment(amount) {
      const { line } = await desk.charge(booking, { price: amount });
      const { payment } = await desk.pay(booking, amount);
      await desk.do('refundPayment', { payment, reason: 'Given back' });
      await desk.do('voidCharge', { line, reason: 'Given back' });
    },
    // Refused when nothing is left to give back.
    return_deposit: () => attempt(() => desk.do('returnDeposit', { booking })),
  };
  for (const { what, amount } of input.events) if (what === 'return_deposit' || isAbove(amount)) await does[what](amount);

  const shift = await shiftReport(desk.store, { shift: desk.ctx.shift });
  const { payments, totals } = await desk.bill(booking);
  return compared(before.depositBalance(input), {
    deposit: money(shift.deposits.taken), remaining_deposit: money(totals.depositHeld), refund_total: money(shift.cashOut), each_refund: payments.filter((p) => p.paidOut).map((p) => money(p.Amount)),
  }, whyOf('hotel_deposit_balance', input));
}

/** Payments of one guest with the charges they were for, then the money received later on the account. */
async function accountOf(payments, collections) {
  const desk = await Desk.open();
  await desk.openShift();
  const { booking } = await desk.book([]);
  for (const { amount, pay_type: payType, reference } of payments.filter((p) => isAbove(p.amount))) {
    if (payType === 'from_deposit') await desk.deposit(booking, amount);
    await desk.charge(booking, { price: amount });
    await desk.pay(booking, amount, { payType, reference });
  }
  const { booking: { Customer: customer } } = await desk.bill(booking);
  for (const { amount, bank, check_number: chequeNumber } of collections.filter((c) => isAbove(c.amount))) {
    const input = { customer, method: 'Cash', bank, chequeNumber };
    // More than is owed is refused, and then only what is owed is taken.
    if (!await attempt(() => desk.do('collectAccount', { ...input, amount: String(amount) }))) await attempt(() => desk.do('collectAccount', input));
  }
  return { statement: await customerStatement(desk.store, { customer }, desk.ctx), shift: await shiftReport(desk.store, { shift: desk.ctx.shift }) };
}

/** The statement counts up what the guest owes. The answer asked for is below zero when the guest owes. */
const owedAsMinus = (closing) => money(dec(closing).neg());

async function guestReceivable(input) {
  const { statement } = await accountOf(input.payments, input.collections.map((amount) => ({ amount })));
  return compared(before.guestReceivable(input), { balance: owedAsMinus(statement.closing) }, whyOf('hotel_guest_receivable', input));
}

async function statementOfAccount(input) {
  const payments = input.bookings.flatMap((b) => b.payments.map((p) => ({ ...p, reference: [p.reference_code, p.reference_number].filter(Boolean).join(' ') })));
  const { statement, shift } = await accountOf(payments, input.collections);
  return compared(before.statementOfAccount(input), {
    rows_shown: count(statement.rows.length), debits: money(shift.byKind.find((row) => row.kind === 'OnAccount')?.amount ?? 0),
    credits: money(shift.byMeans.find((row) => row.means === 'OnCredit')?.received ?? 0), balance: owedAsMinus(statement.closing),
  }, whyOf('hotel_statement_of_account', input));
}

// Printed papers

async function registration(input) {
  const desk = await Desk.open({ day: input.nights.map((night) => night.date).sort()[0] });
  const { booking } = await desk.book(input.nights.map((night) => ({ date: night.date, room: night.room, price: night.rate_charged, beds: isAbove(night.extra_bed_amount) ? 1 : 0, bedPrice: night.extra_bed_amount })));
  const card = await registrationCard(desk.store, { booking }, desk.ctx);
  return compared(before.registrationCard(input), {
    rooms: card.rooms.map((row) => ({ room: row.code, from: row.from, to: row.to, nights: count(row.nights), rate: row.price === null ? 'blank' : money(row.price), total: money(row.total) })), grand_total: money(card.total),
  }, whyOf('hotel_registration_card', input));
}

async function contract(input) {
  const desk = await Desk.open();
  await desk.openShift();
  const forRoom = input.payments.filter((p) => p.for === 'room_night' && isAbove(p.amount));
  const { booking } = await desk.book([...input.function_rooms.map((hall) => ({ price: hall.total, isHall: true })), ...forRoom.map((p) => ({ price: p.amount }))]);
  for (const pack of input.packages) await desk.package(booking, { price: pack.price, guests: pack.extra_guests, guestPrice: pack.price_per_extra_guest });
  await addOthers(desk, booking, input.other_charges);
  for (const { amount } of input.payments.filter((p) => p.for === 'amenity' && isAbove(p.amount))) await desk.charge(booking, { kind: 'Item', price: amount });
  for (const { amount, reference_number: reference } of input.payments) await desk.payMade(booking, amount, { reference });

  const paper = await eventContract(desk.store, { booking }, desk.ctx);
  // The suite leaves the place empty for a payment without a reference. The facts write that as NA, or as nothing.
  const withoutReference = input.payments.some((p) => p.reference_number === '') ? '' : 'NA';
  const { rows } = await salesByKind(desk.store, { from: desk.day, to: desk.day });
  const ofKind = (...kinds) => money(sumOf(rows.filter((row) => kinds.includes(row.kind)), 'total'));
  return compared(before.eventContract(input), {
    packages: ofKind('Package'), function_rooms: ofKind('Function'), other_charges: ofKind('Other', 'Deduction'), total: money(paper.totals.charges), paid: money(paper.totals.paid), balance: money(paper.totals.balance),
    paid_per_reference: paper.payments.map((p) => ({ reference_number: p.Reference ?? withoutReference, amount: money(p.Amount) })),
  }, whyOf('hotel_event_contract', input));
}

// Shifts and periods

async function shiftClose(input) {
  const desk = await Desk.open();
  const { booking } = await desk.book([]);
  const { booking: { Customer: customer } } = await desk.bill(booking);
  // Money given back now, collected on account now or used from a deposit now was paid, charged or left in an earlier shift.
  await desk.openShift({ drawer: 'Earlier shift' });
  const taken = [];
  for (const amount of input.refunds.filter(isAbove)) {
    await desk.charge(booking, { price: amount });
    taken.push((await desk.pay(booking, amount)).payment);
  }
  for (const amount of input.account_collections.filter(isAbove)) {
    await desk.charge(booking, { price: amount });
    await desk.pay(booking, amount, { payType: 'charge_to_account' });
  }
  for (const { amount } of input.payments.filter((p) => p.pay_type === 'from_deposit')) await desk.deposit(booking, amount);

  const shift = await desk.openShift({ openingCount: input.opening_counts });
  for (const { pay_type: payType, amount } of input.payments.filter((p) => isAbove(p.amount))) {
    await desk.charge(booking, { price: amount });
    await desk.pay(booking, amount, { payType });
  }
  for (const amount of input.deposits) await desk.deposit(booking, amount);
  for (const payment of taken) await desk.do('refundPayment', { payment, reason: 'Given back' });
  for (const amount of input.account_collections.filter(isAbove)) await desk.do('collectAccount', { customer, method: 'Cash', amount: String(amount) });
  await desk.do('closeShift', { shift, count: input.closing_counts, counted: { card: number(input.card_slips_amount), cheque: number(input.checks_amount) }, note: 'As counted' });

  const report = await shiftReport(desk.store, { shift });
  const over = report.overShort;
  return compared(before.shiftClose(input), {
    beginning: money(report.openingCash), payments_received: money(moneyBy(report.payments, (p) => p.Kind === 'Payment').received), deposits: money(report.deposits.taken), refunds: money(report.refunds),
    expected_on_hand: money(report.expected.cash), actual_count: money(report.counted.cash), overage: money(over > 0 ? over : 0), deficit: money(over < 0 ? Math.abs(over) : 0),
    saved_card_total: money(report.counted.card), saved_check_total: money(report.counted.cheque),
  }, whyOf('hotel_shift_close', input));
}

const leftOn = (booking) => (booking.checked_out ? dateOf(booking.checked_out) : null);

/** The facts have no dates for the nights. They are the last ones free before the guest left, or from the first day asked for while the guest stays. */
function placeNights({ from_date, bookings }) {
  const taken = new Set();
  const nextFree = (room, day, step) => {
    let free = day;
    while (taken.has(`${room}|${free}`)) free = addDays(free, step);
    taken.add(`${room}|${free}`);
    return free;
  };
  return bookings.map((b) => b.room_nights.map((night) => ({
    room: night.room, price: night.night_total, date: leftOn(b) ? nextFree(night.room, addDays(leftOn(b), -1), -1) : nextFree(night.room, from_date, 1),
  })));
}

/** What the causes need and the facts leave out: the days of the nights and of the shifts. */
export const moreFacts = {
  ...daysOf,
  hotel_room_revenue_report: (input) => ({
    from: input.from_date, to: input.to_date, nights: placeNights(input).flatMap((own, i) => own.map((night) => ({ ...night, status: input.bookings[i].status, left: input.bookings[i].checked_out }))),
  }),
};

async function roomRevenueReport(input) {
  const nights = placeNights(input);
  const desk = await Desk.open({ day: [input.from_date, ...nights.flat().map((night) => night.date)].sort()[0] });
  for (const own of nights.filter((list) => list.length > 0)) await desk.book(own);
  const report = await roomRevenue(desk.store, { from: input.from_date, to: input.to_date });
  return compared(before.roomRevenueReport(input), {
    rooms: report.byRoom.filter((row) => row.nightsSold > 0).map((row) => ({ room: row.room, nights: count(row.nightsSold), revenue: money(row.revenue) })), total_revenue: money(report.revenue),
  }, whyOf('hotel_room_revenue_report', input, moreFacts.hotel_room_revenue_report(input)));
}

/** The report has no rooms in it, so every booking gets rooms of its own. The dates of the nights are not known, and two guests could be put in one room. */
const withOwnRooms = (bookings) => bookings.map((b, i) => ({ ...b, room_nights: b.room_nights.map((night) => ({ ...night, room: `${night.room} of booking ${i + 1}` })) }));

async function salesByTransaction(input) {
  const nights = placeNights({ ...input, bookings: withOwnRooms(input.bookings) });
  const desk = await Desk.open({ day: addDays([input.from_date, ...nights.flat().map((night) => night.date), ...input.bookings.map(leftOn).filter(Boolean)].sort()[0], -1) });
  await desk.openShift();
  const stays = [];
  for (const [i, facts] of input.bookings.entries()) stays.push(await reserve(desk, facts, nights[i]));
  const visits = stays.flatMap(({ arrival, left, work }) => [{ at: `${arrival} 14:00`, run: work.arrive }, ...(left ? [{ at: left, run: work.leave }] : [])]);
  for (const { at, run } of visits.sort((a, b) => (a.at < b.at ? -1 : a.at > b.at ? 1 : 0))) {
    desk.at(dateOf(at), timeOf(at));
    await run();
  }

  const report = await salesByBooking(desk.store, { from: input.from_date, to: input.to_date });
  const facts = new Map(stays.map(({ booking }, i) => [booking, input.bookings[i]]));
  const rows = report.rows.map((row) => {
    const known = knownFacts(facts.get(row.id));
    return {
      booking: facts.get(row.id).booking, day_count: count(row.nights), paid: money(row.paid), vat: known.charges && known.seniors ? money(row.vat) : null,
      senior_pwd_discount: known.seniors ? money(row.statutoryDiscount) : null, discount: known.discount ? money(row.otherDiscount) : null,
    };
  });
  const { totals } = report;
  const total = (name, value) => (rows.some((row) => row[name] === null) ? null : money(value));
  return compared(before.salesByTransactionReport(input), {
    rows, total_paid: total('paid', totals.paid), total_vat: total('vat', totals.vat),
    total_senior_pwd_discount: total('senior_pwd_discount', totals.statutoryDiscount), total_discount: total('discount', totals.otherDiscount),
  }, whyOf('hotel_sales_by_transaction_report', input));
}

/** A stay booked ahead, with what is done when the guest comes and leaves. */
async function reserve(desk, facts, nights) {
  const left = facts.status === 'open' ? null : facts.checked_out;
  const arrival = nights.map((night) => night.date).sort()[0] ?? (left ? addDays(dateOf(left), -1) : desk.day);
  const { booking } = await desk.book(nights.length > 0 ? nights : [{ isHall: true, price: 0, date: arrival }]);
  if (isAbove(facts.discount) && knownFacts(facts).discount) await promoOnBill(desk, booking, { amount: facts.discount });
  return {
    booking, arrival, left,
    work: {
      async arrive() {
        await desk.do('checkIn', { booking });
        await desk.payMade(booking, facts.total_paid);
      },
      leave: () => desk.do('checkOut', { booking, balanceNote: 'As in the facts given' }),
    },
  };
}

/**
 * Facts with a figure the suite does not take, such as a price below zero, have no answer there, or one without that figure. Any other refusal is a
 * fault here.
 */
const answered = (work, earlier) => Object.assign(async (input) => {
  try {
    const answer = await work(input);
    if (!hasFigureOutOfBounds(input)) return answer;
    return { ...answer, reasons: { ...Object.fromEntries(differing(answer).map((field) => [field, 'notTaken'])), ...answer.reasons } };
  } catch (error) {
    if (!['CommandError', 'StoreError'].includes(error.name) || !hasFigureOutOfBounds(input)) throw error;
    return compared(earlier(input), {}, { all: 'notTaken' });
  }
}, { earlier });

export const HOTEL = {
  hotel_room_nights: answered(roomNights, before.roomNights),
  hotel_room_senior_rate: answered(roomSeniorRate, before.roomSeniorRate),
  hotel_room_general_discount: answered(roomGeneralDiscount, before.roomGeneralDiscount),
  hotel_amenity_discount: answered(amenityDiscount, before.amenityDiscount),
  hotel_bill_screen: answered(billScreen, before.billScreen),
  hotel_bill_saved: answered(billSaved, before.billSaved),
  hotel_agent_share: answered(agentShare, before.agentShare),
  hotel_package_total: answered(packageTotals, before.packageTotals),
  hotel_other_charges: answered(otherCharges, before.otherCharges),
  hotel_payment_spread: answered(paymentSpread, before.paymentSpread),
  hotel_deposit_balance: answered(depositBalance, before.depositBalance),
  hotel_open_balance: answered(openBalance, before.openBalance),
  hotel_guest_receivable: answered(guestReceivable, before.guestReceivable),
  hotel_registration_card: answered(registration, before.registrationCard),
  hotel_shift_close: answered(shiftClose, before.shiftClose),
  hotel_daily_cash_report: answered(dailyCashReport, before.dailyCashReport),
  hotel_cash_summary_report: answered(cashSummaryReport, before.cashSummaryReport),
  hotel_accounting_entries_report: answered(accountingEntriesReport, before.accountingEntriesReport),
  hotel_room_revenue_report: answered(roomRevenueReport, before.roomRevenueReport),
  hotel_sales_by_transaction_report: answered(salesByTransaction, before.salesByTransactionReport),
  hotel_statement_of_account: answered(statementOfAccount, before.statementOfAccount),
  hotel_event_contract: answered(contract, before.eventContract),
};
