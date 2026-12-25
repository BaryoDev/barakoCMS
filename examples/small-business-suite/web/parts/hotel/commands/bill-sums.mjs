// What every bill comes to at the end of a day, for the guest ledger and for what guests owe on account.
//
// Charges and payments are never taken away and never change their day or amount: one is added, or one is voided. So the sum of a bill at the end of
// one day is its sum at the end of another, and what was dated between them. The sums at the end of a month are kept with the number of entries they were
// made from, voided ones apart. As long as the store counts the same numbers up to that day, nothing was added or voided since, and the kept sums are right.
// When it does not, or when nothing is kept, everything is read, in parts. That takes longer and is right as well: no list is ever cut off here.
import { ZERO, addDays, countOf, daysBetween, dec, isBlank, listAll } from './common.mjs';
import { fromNearest, keep, keptNear, mayKeep, undisturbed } from '../../shared/kept.mjs';

const OF = 'guestLedger';
const TYPES = ['folioLine', 'payment'];
const PART = 10_000;
const LONG_AGO = '1990-01-01';
/** The store cannot be asked for a state, and a reason is given with every void. */
const VOIDED = { ne: 'no reason at all' };
/** So many month ends are kept in one go when none was before. */
const MONTHS = 24;

const EMPTY = { balance: ZERO, deposit: ZERO, account: ZERO };

/** What a payment does to what is owed on the bill, to the deposit held, and to what the guest owes on account. The same as owedOn and creditLeft. */
const PAYMENT = {
  Payment: (amount, onCredit) => ({ balance: amount.neg(), ...(onCredit && { account: amount }) }),
  Refund: (amount, onCredit) => ({ balance: amount, ...(onCredit && { account: amount.neg() }) }),
  Deposit: (amount) => ({ deposit: amount }),
  DepositReturn: (amount) => ({ deposit: amount.neg() }),
  DepositUse: (amount) => ({ balance: amount.neg(), deposit: amount.neg() }),
  OnAccount: (amount) => ({ account: amount.neg() }),
};
const changeOf = {
  folioLine: (line) => ({ balance: dec(line.LineTotal) }),
  payment: (payment) => PAYMENT[payment.Kind]?.(dec(payment.Amount), payment.MethodKind === 'OnCredit') ?? {},
};

class Sums {
  #bills;

  constructor(rows = []) {
    this.#bills = new Map(rows.map(([booking, balance, deposit, account]) => [booking, { balance: dec(balance), deposit: dec(deposit), account: dec(account) }]));
  }

  add(type, row, sign) {
    if (isBlank(row.Booking) || row.state !== 'Posted') return;
    const sums = { ...(this.#bills.get(row.Booking) ?? EMPTY) };
    for (const [name, amount] of Object.entries(changeOf[type](row))) sums[name] = sign > 0 ? sums[name].add(amount) : sums[name].sub(amount);
    this.#bills.set(row.Booking, sums);
  }

  /** Map booking -> { balance, deposit, account }, without the bills where all three are nought. */
  open() {
    return new Map([...this.#bills].filter(([, sums]) => Object.values(sums).some((amount) => !amount.isZero())));
  }

  rows() {
    return [...this.open()].map(([booking, { balance, deposit, account }]) => [booking, ...[balance, deposit, account].map((amount) => amount.toFixed(2))]);
  }
}

const dated = (after, until) => ({ BusinessDate: { ...(after && { gt: after }), lte: until } });

/** Every entry dated after one day and up to another, however many there are. */
async function eachDated(store, type, { after, until }, work) {
  const where = dated(after, until);
  const count = await countOf(store, type, where);
  if (count === 0) return;
  const from = after ?? LONG_AGO;
  if (count <= PART || daysBetween(from, until) <= 1) {
    (await listAll(store, type, { where })).forEach(work);
    return;
  }
  const middle = addDays(from, Math.floor(daysBetween(from, until) / 2));
  await eachDated(store, type, { after, until: middle }, work);
  await eachDated(store, type, { after: middle, until }, work);
}

const addUp = (store, sums, days, sign = 1) => Promise.all(TYPES.map((type) => eachDated(store, type, days, (row) => sums.add(type, row, sign))));

/** The numbers of entries up to a day, which say whether anything was added or voided. */
async function countsTo(store, until) {
  const counts = await Promise.all(TYPES.flatMap((type) => [dated(null, until), { ...dated(null, until), VoidReason: VOIDED }].map((where) => countOf(store, type, where))));
  return { lines: counts[0], linesVoided: counts[1], payments: counts[2], paymentsVoided: counts[3] };
}

/** What is open at the end of a day: Map booking -> { balance, deposit, account }. No bill with anything open is missing, whatever its state. */
export const openBills = (store, date) => fromNearest(store, OF, date, (until) => countsTo(store, until), async (kept) => {
  const sums = new Sums(kept?.rows);
  if (!kept || kept.until < date) await addUp(store, sums, { after: kept?.until, until: date });
  else if (kept.until > date) await addUp(store, sums, { after: date, until: kept.until }, -1);
  return sums.open();
});

const endOfMonthBefore = (date) => addDays(`${date.slice(0, 7)}-01`, -1);

/** Keeps sums for later, once something was posted or looked at. They are only a help, so nothing depends on whether it worked. */
export async function keepSums(store, ctx, date) {
  try { await keepBillSums(store, ctx, date); } catch (error) { console.warn(`Sums of the bills were not kept: ${error.message}`); }
}

/**
 * Keeps the sums at the end of the month before this day, and of the months before it that have none. It does nothing when they are there. When something
 * is entered or voided in these months while they are added up, it is done again.
 */
export async function keepBillSums(store, ctx, date) {
  if (!mayKeep(store)) return;
  const last = endOfMonthBefore(date);
  const months = await undisturbed(() => countsTo(store, last), () => sumsOfMonths(store, last));
  for (const month of months ?? []) await keep(store, ctx, { of: OF, ...month });
}

/** [{ until, counts, rows }] of the months up to `last` that are not kept, the oldest first. */
async function sumsOfMonths(store, last) {
  const near = await keptNear(store, OF, last, (until) => countsTo(store, until));
  if (near && near.until >= last) return [];
  const ends = [];
  for (let end = last; ends.length < MONTHS && !(near && end <= near.until); end = endOfMonthBefore(end)) {
    const counts = await countsTo(store, end);
    if (counts.lines + counts.payments === 0) break;
    ends.unshift({ until: end, counts });
  }
  const sums = new Sums(near?.rows);
  let after = near?.until;
  for (const month of ends) {
    await addUp(store, sums, { after, until: month.until });
    month.rows = sums.rows();
    after = month.until;
  }
  return ends;
}
