// The three reports over shifts. The facts are played back in a small hotel, shift by shift, and the suite's own reports are read after it.
import { dec } from '../../engine/decimal.mjs';
import { trialBalance } from '../../parts/books/reports.mjs';
import { CODES } from '../../parts/books/chart.mjs';
import { sumOf } from '../../parts/hotel/commands/common.mjs';
import { dayReport, discountRegister, multiShiftSummary } from '../../parts/hotel/reports.mjs';
import { addDays, eachDay } from '../../shell/dates.mjs';
import * as before from '../earlier/hotel.mjs';
import { Desk, figure, isAbove, number } from './hotel-desk.mjs';
import { compared, dateOf, money, timeOf } from './hotel-answer.mjs';
import { whyOf } from './hotel-causes.mjs';

const ANY_DAY = '2026-03-05';
const UNDATED = { amenities: 'Item', packages: 'Package', other_charges: 'Other' };
const least = (days) => [...days].sort()[0];

/** Every shift there is anything about: the ones described, and any other one that money names, on the day of its first payment. */
function shiftsOf({ shifts, payments, deposits, refunds, account_collections: collections }) {
  const known = new Map(shifts.map((shift) => [shift.id, { ...shift }]));
  for (const { shift: id } of [...payments, ...deposits, ...refunds, ...collections]) {
    if (!known.has(id)) known.set(id, { id, date: least(payments.filter((p) => p.shift === id).map((p) => dateOf(p.paid_at))) ?? least(shifts.map((s) => s.date)) ?? ANY_DAY });
  }
  return [...known.values()].sort((a, b) => a.id - b.id);
}

/**
 * facts: { shifts, bookings, payments, deposits, refunds, account_collections }, the last three as { shift, amount }.
 * Gives { desk, shifts }, each shift with `stored`, its id in the store.
 */
async function playBack(facts) {
  const shifts = shiftsOf(facts);
  const nights = facts.bookings.flatMap((b) => [...b.room_nights, ...b.function_rooms].map((line) => line.date));
  const desk = await Desk.open({ day: addDays(least([...nights, ...shifts.map((s) => s.date)]) ?? ANY_DAY, -1) });
  await desk.openShift({ drawer: 'Earlier shift' });
  const bookings = await bookAll(desk, facts);
  const waiting = await earlierMoney(desk, facts, bookings);
  const lines = chargesByShift(facts, shifts);

  for (const shift of shifts) {
    desk.at(shift.date, '06:00');
    shift.stored = await desk.openShift({ drawer: `Drawer ${shift.id}`, openingCount: shift.opening_counts });
    for (const { booking, kind, line } of lines.get(shift.id) ?? []) await chargeLine(desk, bookings.get(booking), kind, line);
    await moneyOfShift(desk, facts, shift, bookings, waiting);
    if (shift.closing_counts) await desk.do('closeShift', { shift: shift.stored, count: shift.closing_counts, counted: { card: number(shift.card_slips_amount), cheque: number(shift.checks_amount) }, note: 'As counted' });
  }
  return { desk, shifts };
}

/** Every booking with its rooms and halls. A payment can also name a booking that is not described. */
async function bookAll(desk, { bookings, payments }) {
  const made = new Map();
  for (const { booking, guest, room_nights: rooms, function_rooms: halls } of bookings) {
    const nights = [
      // A price without a discount mark is the price agreed for the night, whatever it was at first.
      ...rooms.map((line) => ({ date: line.date, room: line.room, price: discountOf(line) ? line.original_rate : line.rate_charged, beds: isAbove(line.extras) ? 1 : 0, bedPrice: line.extras })),
      ...halls.map((line) => ({ date: line.date, room: line.room, price: line.total, isHall: true })),
    ];
    const { booking: id, rooms: held } = await desk.book(nights, { guest });
    const main = await desk.roomLines(id, held);
    for (const [i, line] of rooms.entries()) await giveDiscount(desk, id, main[i], discountOf(line));
    made.set(booking, id);
  }
  for (const name of new Set(payments.map((p) => p.booking).filter((one) => !made.has(one)))) made.set(name, (await desk.book([])).booking);
  return made;
}

/** The extras of these nights were charged in full, so the discount goes on the room alone. */
function discountOf(line) {
  if (line.senior_or_pwd) return { isSenior: true };
  const off = figure(line.original_rate).sub(figure(line.rate_charged));
  return line.general_discount && isAbove(off) ? { amount: off.toFixed(2) } : null;
}

async function giveDiscount(desk, booking, line, discount) {
  if (!discount) return;
  if (discount.isSenior) await desk.senior(booking, { lines: [line.id] });
  else await desk.promo(booking, { amount: discount.amount, lines: [line.id] });
}

/** Items, packages and other charges have no date. They were on the bill when they were first paid, or in the first shift. */
function chargesByShift({ bookings, payments }, shifts) {
  const found = new Map();
  for (const { booking, ...lists } of bookings) {
    for (const [name, kind] of Object.entries(UNDATED)) {
      for (const line of lists[name] ?? []) {
        const [first = shifts[0]?.id] = payments.filter((p) => p.for_line === line.line).map((p) => p.shift).sort((a, b) => a - b);
        found.set(first, [...(found.get(first) ?? []), { booking, kind, line }]);
      }
    }
  }
  return found;
}

function chargeLine(desk, booking, kind, line) {
  const byPiece = line.quantity && figure(line.price_after_discount).mul(line.quantity).eq(figure(line.total));
  return desk.charge(booking, { kind, name: line.item, ...(byPiece ? { price: line.price_after_discount, qty: number(line.quantity) } : { price: line.total }) });
}

/** What the shifts give back, collect on account or use from a deposit was paid, charged or left before them. */
async function earlierMoney(desk, { payments, refunds, account_collections: collections }, bookings) {
  for (const p of payments.filter((one) => one.pay_type === 'from_deposit')) await desk.deposit(bookings.get(p.booking), p.amount);
  const { booking } = await desk.book([]);
  const { booking: { Customer: customer } } = await desk.bill(booking);
  const paid = [];
  for (const { shift, amount } of refunds.filter((one) => isAbove(one.amount))) {
    await desk.charge(booking, { price: amount });
    paid.push({ shift, ...await desk.pay(booking, amount) });
  }
  for (const { amount } of collections.filter((one) => isAbove(one.amount))) {
    await desk.charge(booking, { price: amount });
    await desk.pay(booking, amount, { payType: 'charge_to_account' });
  }
  return { booking, customer, paid };
}

async function moneyOfShift(desk, facts, shift, bookings, { booking: sundry, customer, paid }) {
  const ofShift = (rows) => rows.filter((row) => row.shift === shift.id && isAbove(row.amount));
  for (const { amount } of ofShift(facts.deposits)) await desk.deposit(sundry, amount);
  for (const { payment } of paid.filter((one) => one.shift === shift.id)) await desk.do('refundPayment', { payment, reason: 'Given back' });
  for (const { amount } of ofShift(facts.account_collections)) await desk.do('collectAccount', { customer, method: 'Cash', amount: String(amount) });

  const known = new Set(facts.bookings.flatMap((b) => ['room_nights', 'function_rooms', ...Object.keys(UNDATED)].flatMap((name) => (b[name] ?? []).map((line) => line.line))));
  for (const p of ofShift(facts.payments).sort((a, b) => (a.paid_at < b.paid_at ? -1 : a.paid_at > b.paid_at ? 1 : 0))) {
    desk.at(dateOf(p.paid_at), timeOf(p.paid_at), shift.date);
    await desk.payMade(bookings.get(p.booking), p.amount, { payType: p.pay_type, isRemoved: !known.has(p.for_line) });
  }
  desk.at(shift.date, '22:00');
}

const meansOf = (report, means) => report.byMeans.find((row) => row.means === means)?.received ?? 0;

/** The facts of the report of one shift, in the shape of those of several. */
function asSeveral({ shift, bookings, payments, ...lists }) {
  const ofShift = (list) => list.map((amount) => ({ shift: shift.id, amount }));
  return { shifts: [shift], bookings, payments, deposits: ofShift(lists.deposits), refunds: ofShift(lists.refunds), account_collections: ofShift(lists.account_collections) };
}

export async function dailyCashReport(input) {
  const { desk, shifts } = await playBack(asSeveral(input));
  const report = await dayReport(desk.store, { date: input.shift.date, shift: shifts.find((s) => s.id === input.shift.id).stored }, desk.ctx);
  return compared(before.dailyCashReport(input), {
    credit_rows: report.payments.filter((p) => p.MethodKind === 'OnCredit').map((p) => ({ guest: p.guest, amount: money(p.Amount) })), credit_total: money(meansOf(report, 'OnCredit')), by_deposit_total: money(report.deposits.used),
    initial_cash: money(report.openingCash), total_sales: money(report.vat.total), deposits: money(report.deposits.taken), refunds: money(report.refunds),
    account_collections: money(report.byKind.find((row) => row.kind === 'OnAccount')?.amount ?? 0), running_total: money(report.expectedCash), closing_total: money(report.countedCash),
    // The suite counts less what was expected, and the answer asked for is the other way round.
    deficit_or_overage: money(dec(report.overShort).neg()),
  }, { all: 'perBill', ...whyOf('hotel_daily_cash_report', input, daysOf.hotel_daily_cash_report(input)) });
}

function chosenOf({ from_shift, to_shift }, shifts) {
  const [low, high] = [Math.min(from_shift, to_shift), Math.max(from_shift, to_shift)];
  return shifts.filter((s) => s.id >= low && s.id <= high);
}

const periodOf = (chosen) => ({ from: least(chosen.map((s) => s.date)), to: chosen.map((s) => s.date).sort().at(-1) });

/** The days the causes are worked out with, or null when there is no shift in the range. */
function daysOfRange(input) {
  const shifts = shiftsOf(input);
  const chosen = chosenOf(input, shifts);
  return chosen.length > 0 ? { ...periodOf(chosen), shifts } : null;
}
export const daysOf = { hotel_daily_cash_report: (input) => ({ shifts: shiftsOf(asSeveral(input)) }), hotel_cash_summary_report: daysOfRange, hotel_accounting_entries_report: daysOfRange };

export async function cashSummaryReport(input) {
  const { desk, shifts } = await playBack(input);
  const earlier = before.cashSummaryReport(input);
  const chosen = chosenOf(input, shifts);
  if (chosen.length === 0) return compared(earlier, {}, { all: 'noShift' });
  const { rows, totals } = await multiShiftSummary(desk.store, { shifts: chosen.map((s) => s.stored) });
  const register = await discountRegister(desk.store, periodOf(chosen));
  // The answer asked for shows a discount as an amount below zero.
  const given = (kind) => money(dec(register.totals.find((row) => row.kind === kind)?.discount ?? 0).neg());
  return compared(earlier, {
    room_senior_discount: given('Senior'), room_general_discount: given('Promo'), total_deposits: money(totals.deposits), total_refunds: money(totals.refunds),
    deficit: money(sumOf(rows.filter((row) => row.overShort < 0), 'overShort').abs()), overage: money(sumOf(rows.filter((row) => row.overShort > 0), 'overShort')), total_cash: money(totals.cash),
  }, { all: 'perBill', ...whyOf('hotel_cash_summary_report', input, daysOf.hotel_cash_summary_report(input)) });
}

export async function accountingEntriesReport(input) {
  const { desk, shifts } = await playBack(input);
  const earlier = before.accountingEntriesReport(input);
  const chosen = chosenOf(input, shifts);
  if (chosen.length === 0) return compared(earlier, {}, { all: 'noShift' });
  const period = periodOf(chosen);
  for (const date of eachDay(period.from, period.to)) {
    desk.at(date, '23:00');
    await desk.do('postDay', { date });
  }
  const { rows, totals } = await trialBalance(desk.store, period);
  const on = (codes, side) => money(sumOf(rows.filter((row) => codes.includes(row.code)), side));
  // A deduction is a debit on the account of the income it lowers.
  const earned = (code) => money(rows.filter((row) => row.code === code).reduce((sum, row) => sum.add(row.credits).sub(row.debits), dec(0)));
  return compared(earlier, {
    cash_on_hand: on([CODES.cash], 'debits'), cash_equivalents: on([CODES.cardClearing, CODES.chequesOnHand], 'debits'), guest_ledger: on([CODES.receivable], 'debits'), senior_discount: on([CODES.seniorDiscount], 'debits'),
    deficit: on([CODES.overShort], 'debits'), overage: on([CODES.overShort], 'credits'), room_revenue: earned(CODES.roomIncome), function_revenue: earned(CODES.otherIncome),
    output_vat: earned(CODES.outputVat), total_debit: money(totals.debits), total_credit: money(totals.credits),
  }, {
    promo_discount: 'promoInPrice', total_debit: 'entryBalances', total_credit: 'entryBalances', ...whyOf('hotel_accounting_entries_report', input, daysOf.hotel_accounting_entries_report(input)),
  });
}
