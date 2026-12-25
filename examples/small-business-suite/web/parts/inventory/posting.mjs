// Posting a day to the books. A day is posted as one balanced entry. Posting it again compares what the day says now with what was
// posted, and posts only the difference, so nothing in the books is ever changed or counted twice.
import { CODES, MEANS } from '../books/chart.mjs';
import { STEP_LIMIT, ZERO, between, byId, command, create, dec, fail, isDay, listAll, orZero } from './commands/common.mjs';

export { CODES, MEANS };

/** The accounts the till and the stock post to, by what they are used for. All of them are in the starter chart. */
export const POSTS_TO = Object.freeze({
  receivable: CODES.receivable, customerDeposits: CODES.depositsHeld, outputVat: CODES.outputVat, sales: CODES.salesIncome, salesReturns: CODES.salesReturns,
  statutoryDiscount: CODES.seniorDiscount, otherDiscount: CODES.otherDiscount, costOfSales: CODES.costOfSales, inventory: CODES.inventory, inputVat: CODES.inputVat,
  payable: CODES.payable, stockLoss: CODES.stockLoss, supplies: CODES.supplies, openingStock: CODES.ownerEquity, overShort: CODES.overShort,
});

/** Money paid out by cheque or transfer leaves the bank; only cash and e-wallet are held in the shop. */
export const paidFrom = (kind) => (kind === 'Cash' || kind === 'EWallet' ? MEANS[kind] : CODES.bank);

/**
 * The names an entry is written under. A name that is not found stops the posting. An earlier edition wrote `before` in its place, so that is what the day
 * is compared with: a day it posted stays as it is.
 */
export class People {
  #found;
  #nameOf;
  #missing = new Set();
  #names;

  /** `found` has everybody who is or was on something of the day, also of what was voided, so that a posted name none of them has today is an old one. */
  constructor(found, nameOf, before) {
    this.#found = found;
    this.#nameOf = nameOf;
    this.before = before;
    this.#names = new Set([...found.values()].map(nameOf));
  }

  /** `whose` says in words who it is, for the message. */
  of(id, whose) {
    const name = this.#found.has(id) ? this.#nameOf(this.#found.get(id)) : '';
    if (!name) this.#missing.add(whose);
    return name || this.before;
  }

  /** Whether somebody of the day has this name now. Amounts without a name are nobody's, unless an earlier edition left the name out there. */
  has(name) {
    return name !== this.before && (name === '' || this.#names.has(name));
  }

  get problem() {
    return this.#missing.size === 0 ? '' : `Name not found: ${[...this.#missing].join(', ')}. This day cannot be posted until it is found.`;
  }
}

/** Adds up signed amounts by account and party: a debit is above zero, a credit below. */
export class Entry {
  sums = new Map();

  constructor(people) {
    this.people = people;
  }

  add(account, amount, party = '') {
    const key = `${account}|${party}`;
    this.sums.set(key, (this.sums.get(key) ?? ZERO).add(amount));
    return this;
  }

  minus(other) {
    for (const [key, amount] of other.sums) this.sums.set(key, (this.sums.get(key) ?? ZERO).sub(amount));
    return this;
  }

  /**
   * Takes out what differs in the name alone: an amount under a name that nobody has any more, against the same amount on the same account under a name of
   * today. What moved from one person to another stays, for both of them are still there.
   */
  withoutRenamed() {
    const accounts = new Map();
    for (const [key, amount] of [...this.sums].filter(([, value]) => !value.isZero())) {
      const at = key.indexOf('|');
      const rows = accounts.get(key.slice(0, at)) ?? accounts.set(key.slice(0, at), []).get(key.slice(0, at));
      rows.push({ key, amount, isOld: !(this.people?.has(key.slice(at + 1)) ?? true) });
    }
    for (const rows of accounts.values()) for (const key of onlyRenamed(rows)) this.sums.delete(key);
    return this;
  }

  lines() {
    const rows = [...this.sums].filter(([, amount]) => !amount.isZero()).sort(([a], [b]) => (a < b ? -1 : 1));
    return rows.map(([key, amount]) => {
      const Account = key.slice(0, key.indexOf('|'));
      const Party = key.slice(Account.length + 1);
      const side = amount.cmp(0) > 0 ? { Debit: amount.toNumber(), Credit: 0 } : { Debit: 0, Credit: amount.neg().toNumber() };
      return { Account, ...side, ...(Party && { Party }) };
    });
  }
}

/** The keys of the rows of one account that differ in the name alone. */
function onlyRenamed(rows) {
  const left = new Set(rows);
  for (const old of rows.filter(({ isOld }) => isOld)) {
    const now = [...left].find(({ isOld, amount }) => !isOld && amount.add(old.amount).isZero());
    if (now) { left.delete(old); left.delete(now); }
  }
  // Two old names can have become one.
  const rest = [...left];
  const isRest = rest.some(({ isOld }) => isOld) && rest.reduce((sum, { amount }) => sum.add(amount), ZERO).isZero();
  return rows.filter((row) => isRest || !left.has(row)).map(({ key }) => key);
}

function posted(journals) {
  const entry = new Entry();
  for (const line of journals.flatMap((journal) => journal.Lines)) entry.add(line.Account, dec(line.Debit).sub(line.Credit), line.Party);
  return entry;
}

/** The step that brings the books to `wanted` for this origin and day, or none when they already are there. `look` is for showing it only: a name that was not found is then in `problem`. */
export async function postDifference(store, ctx, { origin, date, wanted, what, look = false }) {
  const SourceId = `${origin}:${date}`;
  const before = await listAll(store, 'journal', { where: { SourceId } });
  const problem = wanted.people?.problem ?? '';
  const left = wanted.minus(posted(before));
  const isAsPosted = left.lines().length === 0;
  if (problem && !look && !isAsPosted) fail(problem, 'date');
  const Lines = (problem ? left : left.withoutRenamed()).lines();
  if (Lines.length === 0) return command(ctx, [], { id: null, posted: false });
  const off = Lines.reduce((sum, line) => sum.add(line.Debit).sub(line.Credit), ZERO);
  if (!off.isZero()) fail(`The entry for ${date} does not balance by ${off.toFixed(2)}. Nothing was posted.`);
  if (Lines.length > STEP_LIMIT * 2) fail('This day has too many different suppliers and accounts for one entry.');
  const step = create('journal', ctx.id(), {
    BusinessDate: date, Period: date.slice(0, 7), Key: `${SourceId}:${before.length + 1}`, Origin: origin, SourceId, Lines,
    Description: before.length === 0 ? `${what} of ${date}` : `${what} of ${date}, correction ${before.length}`,
  });
  return command(ctx, [step], { id: step.id, posted: true, correction: before.length > 0, problem });
}

/**
 * { date }. Goods received and returned, payments to suppliers, opening stock, adjustments and own use. Stock sold is posted with the
 * till's day. Stock taken for a job (an issue that names one) is posted by the part that owns the job.
 */
export async function postDay(store, { date, look }, ctx) {
  if (!isDay(date)) fail('Choose the day.', 'date');
  const day = { from: date, to: date };
  const [lines, moves, payments, suppliers] = await Promise.all([
    between(store, 'receiptLine', day), between(store, 'stockMove', day), between(store, 'supplierPayment', day), listAll(store, 'supplier'),
  ]);
  const people = new People(byId(suppliers), (supplier) => supplier.Name, '');
  const wanted = new Entry(people);
  for (const line of lines) postDelivery(wanted, line, people.of(line.Supplier, 'the supplier of a delivery'));
  for (const move of moves) if (!(await isForAJob(store, move))) postMove(wanted, move);
  for (const payment of payments.filter((row) => row.state === 'Posted')) {
    wanted.add(POSTS_TO.payable, dec(payment.Amount), people.of(payment.Supplier, `the supplier of payment ${payment.Number}`)).add(paidFrom(payment.MethodKind), dec(payment.Amount).neg());
  }
  return postDifference(store, ctx, { origin: 'Stock', date, wanted, what: 'Stock and purchases', look });
}

function postDelivery(entry, line, supplier) {
  const toStock = orZero(line.StockValue).add(orZero(line.CostFix));
  entry.add(POSTS_TO.payable, dec(line.LineTotal).neg(), supplier).add(POSTS_TO.inputVat, dec(line.InputVat)).add(POSTS_TO.inventory, toStock);
  // For stock: goods returned at another cost than average, and goods sold before they arrived. Without stock: used at once.
  entry.add(line.Level ? POSTS_TO.costOfSales : POSTS_TO.supplies, dec(line.NetCost).sub(toStock));
}

async function isForAJob(store, move) {
  if (move.Kind === 'IssueBack') return Boolean((await store.get(move.SourceId))?.data.SourceId);
  return move.Kind === 'Issue' && Boolean(move.SourceId);
}

const AGAINST = {
  Opening: () => POSTS_TO.openingStock,
  Adjust: (move) => (move.Reason === 'OwnUse' ? POSTS_TO.supplies : POSTS_TO.stockLoss),
  Count: () => POSTS_TO.stockLoss,
  Issue: () => POSTS_TO.supplies,
  IssueBack: () => POSTS_TO.supplies,
};

const IN_PAIRS = new Set(['TransferOut', 'TransferIn', 'ConvertOut', 'ConvertIn']);

function postMove(entry, move) {
  // Both sides of a transfer or of an opened pack are here on the same day, so only a cost correction on the arriving side can remain.
  if (IN_PAIRS.has(move.Kind)) entry.add(POSTS_TO.inventory, dec(move.StockValue)).add(POSTS_TO.costOfSales, dec(move.StockValue).neg());
  const against = AGAINST[move.Kind]?.(move);
  if (against) entry.add(POSTS_TO.inventory, dec(move.StockValue)).add(against, dec(move.StockValue).neg());
  if (against || IN_PAIRS.has(move.Kind)) entry.add(POSTS_TO.inventory, orZero(move.CostFix)).add(POSTS_TO.costOfSales, orZero(move.CostFix).neg());
}
