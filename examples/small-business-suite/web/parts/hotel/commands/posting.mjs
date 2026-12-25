// Posts a day to the books. It works out what the day should come to and posts only what is not there yet, so it can run any
// number of times and a late change is caught up with a second, smaller entry.
import { CODES, MEANS } from '../../books/chart.mjs';
import { ZERO, command, create, dayFrom, dayText, dec, fail, flat, listAll, stored, today } from './common.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { isPaidOut } from './money.mjs';
import { unchargedNights, unchargedText } from './uncharged.mjs';

export { keepSums } from './bill-sums.mjs';

const INCOME = {
  Room: [CODES.roomIncome, 'Rooms'], ExtraBed: [CODES.roomIncome, 'Extra beds'], LateCheckOut: [CODES.roomIncome, 'Late check-out'],
  ExtraBreakfast: [CODES.foodIncome, 'Breakfast'], Restaurant: [CODES.foodIncome, 'Restaurant'],
};
const OTHER_INCOME = { Item: 'Items', Function: 'Function rooms', Package: 'Packages', Other: 'Other charges', Deduction: 'Deductions' };
const incomeOf = (kind) => INCOME[kind] ?? [CODES.otherIncome, OTHER_INCOME[kind] ?? 'Other charges'];
const LAW = new Set(['Senior', 'PWD']);

/** Signed amounts by account and what they are for: above zero is a debit. */
class Entry {
  amounts = new Map();

  add(account, memo, amount) {
    const key = `${account}|${memo}`;
    this.amounts.set(key, (this.amounts.get(key) ?? ZERO).add(amount));
  }

  /** An earlier edition may have called the same amount by another name. That is no reason to post again. */
  movesNothing() {
    const accounts = new Map();
    for (const [key, amount] of this.amounts) { const [account] = key.split('|'); accounts.set(account, (accounts.get(account) ?? ZERO).add(amount)); }
    return [...accounts.values()].every((amount) => amount.isZero());
  }

  lines() {
    return [...this.amounts].filter(([, amount]) => !amount.isZero()).sort(([a], [b]) => (a < b ? -1 : 1)).map(([key, amount]) => {
      const [Account, Memo] = key.split('|');
      const value = stored(amount.abs());
      return amount.cmp(0) > 0 ? { Account, Debit: value, Credit: 0, Memo } : { Account, Debit: 0, Credit: value, Memo };
    });
  }
}

/** What a guest took at the till is posted there, with its VAT. Income is posted before a senior or PWD discount, which has its own account. Other discounts are already off the price. */
function addCharge(entry, line) {
  if (line.Sale) return;
  const [account, memo] = incomeOf(line.Kind);
  const discount = LAW.has(line.DiscountKind) ? dec(line.StatutoryDiscount ?? 0) : ZERO;
  entry.add(CODES.guestLedger, 'Charges to guests', dec(line.LineTotal));
  entry.add(account, memo, dec(line.VatableSales).add(line.ExemptSales).add(discount).neg());
  entry.add(CODES.seniorDiscount, 'Senior and PWD discount', discount);
  entry.add(CODES.outputVat, 'Output VAT', dec(line.VatAmount).neg());
  entry.add(CODES.serviceChargePayable, 'Service charge', dec(line.ServiceCharge).neg());
}

function addPayment(entry, payment) {
  const amount = isPaidOut(payment) ? dec(payment.Amount).neg() : dec(payment.Amount);
  const isDeposit = ['Deposit', 'DepositReturn'].includes(payment.Kind);
  if (payment.Kind === 'OnAccount') entry.add(CODES.receivable, 'Received on account', amount.neg());
  else if (isDeposit) entry.add(CODES.depositsHeld, 'Guest deposits', amount.neg());
  else entry.add(CODES.guestLedger, 'Payments of guests', amount.neg());

  if (payment.Kind === 'DepositUse') entry.add(CODES.depositsHeld, 'Guest deposits', amount);
  else if (payment.MethodKind === 'OnCredit') entry.add(CODES.receivable, 'Charged to account', amount);
  else entry.add(MEANS[payment.MethodKind], 'Money received and paid out', amount);
}

/** A shift that only sold at the till belongs to the till's own posting. */
async function addOverShort(entry, store, shift) {
  const { payments, expected } = await drawerFigures(store, shift);
  if (payments.length > 0 && payments.every((p) => p.Sale && !p.Booking)) return;
  const over = dec(shift.CountedCash).sub(expected.cash);
  entry.add(CODES.cash, 'Counted over or short', over);
  entry.add(CODES.overShort, 'Counted over or short', over.neg());
}

/** What the books should show for this day, from the charges, payments and closed shifts as they are now. */
export async function dayEntry(store, date) {
  const where = { BusinessDate: date };
  const [lines, payments, shifts] = await Promise.all([
    listAll(store, 'folioLine', { where, state: 'Posted' }), listAll(store, 'payment', { where, state: 'Posted' }), listAll(store, 'shift', { where, state: 'Closed' }),
  ]);
  const entry = new Entry();
  for (const line of lines) addCharge(entry, line);
  for (const payment of payments) if (payment.Booking) addPayment(entry, payment);
  for (const shift of shifts) await addOverShort(entry, store, shift);
  return entry;
}

/** Nights of this day whose guest came and that have no charge. A free night has one of 0. */
export async function unchargedOn(store, date) {
  const [nights, lines] = await Promise.all([listAll(store, 'roomNight', { where: { Night: date }, state: 'Held' }), listAll(store, 'folioLine', { where: { Night: date }, state: 'Posted' })]);
  const free = await unchargedNights(store, nights, lines);
  const bookings = await Promise.all(free.map((night) => store.get(night.Booking)));
  return free.map((night, i) => ({ ...night, booking: bookings[i] && flat(bookings[i]) })).filter(({ booking }) => ['InHouse', 'CheckedOut'].includes(booking?.state));
}

const markOf = (date) => `hotel:${date}:`;

/** What was posted for this day so far. */
export const postedOn = async (store, date) => (await listAll(store, 'journal', { where: { BusinessDate: date } })).filter((journal) => journal.Key.startsWith(markOf(date)));

/** The same, with the lines the books still lack. */
export async function leftToPost(store, date) {
  const [entry, posted] = await Promise.all([dayEntry(store, date), postedOn(store, date)]);
  for (const line of posted.flatMap((journal) => journal.Lines)) entry.add(line.Account, line.Memo, dec(line.Credit).sub(line.Debit));
  return { posted, lines: entry.movesNothing() ? [] : entry.lines() };
}

export async function postDay(store, input, ctx) {
  const date = dayFrom(input.date, 'date', 'business');
  if (date > today(ctx)) fail(`${dayText(date)} is still to come.`, 'date');
  const [{ posted, lines }, warnings] = await Promise.all([leftToPost(store, date), unchargedOn(store, date).then((nights) => unchargedText(store, nights))]);
  if (lines.length === 0) return { steps: [], key: ctx.id(), result: { id: null, posted: false, date, lines: [], warnings } };

  const step = create('journal', ctx.id(), {
    BusinessDate: date, Period: date.slice(0, 7), Key: `${markOf(date)}${posted.length + 1}`, Origin: 'Hotel',
    Description: posted.length === 0 ? `Hotel, ${dayText(date)}` : `Hotel, ${dayText(date)}, changes since it was posted`, Lines: lines,
  });
  return command(ctx, [step], { id: step.id, posted: true, date, lines, warnings });
}
