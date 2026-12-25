// What is still owed on sales on account. A few sales are opened one by one. Many, as of a customer who buys daily or of all customers together, are read
// in pages with their money and what came back of them, because four questions for each of a few hundred sales keep a server busy for minutes.
import { flat } from '../hotel/commands/common.mjs';
import { countOf } from '../../engine/whole.mjs';
import { addDays } from '../../shell/dates.mjs';
import { listAll } from '../inventory/commands/common.mjs';
import { loadSale, positionOf } from './commands/money.mjs';
import { salesMaybeOwed } from './on-account.mjs';

const [FEW, PAGE, QUESTIONS] = [5, 100, 4];
const ALWAYS = '1990-01-01';
/** The clock of another till may be behind, and a payment then seems to be older than its sale. */
const CLOCKS_DIFFER = 3;

/** The sales with these ids that are found in fewer questions than one for each, by id. Most that is owed is new, and what is old is asked for alone. */
async function listed(store, ids, customer) {
  const wanted = new Set(ids);
  const where = { DueDate: { gte: ALWAYS }, ...(customer && { Customer: customer }) };
  for (let limit = Math.ceil(ids.length / PAGE) * 2 * PAGE; ; limit *= 4) {
    const read = await store.list('sale', { where, limit });
    const found = read.filter(({ id }) => wanted.has(id)).map(flat);
    if (!read.capped || (ids.length - found.length) * PAGE <= limit) return found;
  }
}

const bySale = (rows, field) => Map.groupBy(rows, (row) => row[field]);
const hasAll = ({ Tenders }, payments) => payments.filter(({ Seq }) => Seq <= Tenders).length === Tenders;

/** These sales with their payments and returns, by id. One whose payments are not all there is left out, and so is each when that takes fewer questions. */
async function withMoney(store, sales) {
  const known = sales.filter((sale) => sale.Kind === 'Sale' && sale.CompletedAt);
  if (known.length === 0) return new Map();
  const since = { gte: addDays(known.map(({ CompletedAt }) => CompletedAt.slice(0, 10)).sort()[0], -CLOCKS_DIFFER) };
  const customers = new Set(known.map(({ Customer }) => Customer));
  const paid = { Customer: customers.size === 1 ? [...customers][0] : { ne: '' }, PaidAt: since };
  if (await countOf(store, 'payment', paid) > known.length * QUESTIONS * PAGE) return new Map();
  const [payments, slips] = await Promise.all([listAll(store, 'payment', { where: paid }), listAll(store, 'sale', { where: { ReturnOf: { ne: '' }, CompletedAt: since } })]);
  const [money, back] = [bySale(payments, 'Sale'), bySale(slips.filter(({ state }) => state === 'Completed'), 'ReturnOf')];
  // The server finishes a sale only when its total is that of its lines, so the lines need not be read.
  const whole = (sale) => ({ sale, lines: [{ BusinessDate: sale.BusinessDate, LineTotal: sale.Total }], payments: money.get(sale.id) ?? [] });
  const all = known.map((sale) => ({ ...whole(sale), returns: (back.get(sale.id) ?? []).map(whole) }));
  return new Map(all.filter((one) => [one, ...one.returns].every(({ sale, payments: own }) => hasAll(sale, own))).map((one) => [one.sale.id, one]));
}

/** These sales, in the same order, with where each stands: { sale, payments, returns, goods, money, deposit, owed }. */
export async function standings(store, ids, { customer, date } = {}) {
  const together = ids.length > FEW ? await withMoney(store, await listed(store, ids, customer)).catch(onlyWithConnection) : new Map();
  const found = await Promise.all(ids.map((id) => together.get(id) ?? loadSale(store, id)));
  return found.map((one) => ({ ...one, ...positionOf(one, date) }));
}

/** This device may hold each of the sales and not the whole lists. */
function onlyWithConnection(error) {
  if (!error.cutOff) throw error;
  return new Map();
}

/** Completed sales with a part on account, with what is still owed on each, the first due first. */
export async function openAccounts(store, { customer, date } = {}) {
  const rows = await standings(store, await salesMaybeOwed(store, { customer, date }), { customer, date });
  return rows.filter(({ sale, owed }) => sale.Kind !== 'Return' && !owed.isZero()).sort((a, b) => ((a.sale.DueDate ?? '') + a.sale.Number < (b.sale.DueDate ?? '') + b.sale.Number ? -1 : 1));
}
