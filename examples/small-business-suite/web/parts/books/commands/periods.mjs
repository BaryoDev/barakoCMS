// Closing and reopening a month, and closing a year's income and expenses into retained earnings.
import { CODES } from '../chart.mjs';
import { isIncomeOrExpense, linesOf, loadLedger, net, sumLines, withoutDay } from '../ledger.mjs';
import { ZERO, command, compare, create, fail, monthOf, needText, pastDate, transition } from './common.mjs';
import { journalStep, refuseBeforeClosedYear, signedLine } from './entries.mjs';

const MONTH = /^[0-9]{4}-(0[1-9]|1[0-2])$/;
const LINES_PER_ENTRY = 199;
/** A batch holds 100 steps, and three are for the turn of the books. */
const AT_ONCE = 97;

async function periodsOf(store) {
  const [closes, { entries }] = await Promise.all([store.list('periodClose', { state: 'Closed' }), loadLedger(store)]);
  return { closes, closed: new Set(closes.map((entry) => entry.data.Period)), used: monthsOf(entries), wrong: withoutDay(entries) };
}

/** The months that hold entries. An earlier edition also took months that do not exist, which nobody can close. */
export const monthsOf = (entries) => [...new Set(entries.map(({ data }) => data.Period))].filter((month) => MONTH.test(month)).sort(compare);

/** A close would leave the entry out of the reports of its month, or put it into another. */
function refuseWithoutDay([entry], field) {
  if (entry) fail(`The entry ${entry.data.Number} is dated ${entry.data.BusinessDate}, which is not a day of the calendar. Reverse it in the journal, then write it again with the right date.`, field);
}

/** The months between the first of `known` and `end` that are not among them. They hold no entry and are closed with `end`. */
export function emptyMonths(known, end) {
  const have = new Set(known);
  const first = [...have].sort(compare)[0] ?? end;
  return [...monthsFrom(first, end)].filter((month) => !have.has(month)).slice(1 - AT_ONCE);
}

/** The months from one to another, the last not included. */
function* monthsFrom(first, end) {
  let [year, month] = first.split('-').map(Number);
  for (let period = first; period < end; period = `${year}-${String(month).padStart(2, '0')}`) {
    yield period;
    [year, month] = month === 12 ? [year + 1, 1] : [year, month + 1];
  }
}

/**
 * { period: 'YYYY-MM', note }: after this the month takes no entry, nor do the empty months before it, which are closed with it. An open shift
 * could still sell into a month, so there may be none.
 */
export async function closeMonth(store, input, ctx) {
  const { period } = input;
  if (!MONTH.test(period ?? '')) fail('Choose the month to close.', 'period');
  if (period >= monthOf(ctx.businessDate)) fail(`The month ${period} is not over yet.`, 'period');
  const { closed, used, wrong } = await periodsOf(store);
  if (closed.has(period)) fail(`The month ${period} is already closed.`, 'period');
  refuseWithoutDay(wrong.filter(({ data }) => data.Period <= period && !closed.has(data.Period)), 'period');
  const earlier = used.find((month) => month < period && !closed.has(month));
  if (earlier) fail(`Close ${earlier} first.`, 'period');
  const empty = emptyMonths([...used, ...closed], period);
  const [open] = (await store.list('shift', { state: 'Open' })).filter(({ data }) => [...empty, period].includes(monthOf(data.BusinessDate)));
  if (open) fail(`The shift ${open.data.Number ?? ''} of ${open.data.BusinessDate} at ${open.data.Drawer} is still open. Close it first.`, 'period');
  const id = ctx.id();
  const close = (month, key, Note) => create('periodClose', key, { Period: month, ClosedBy: ctx.user?.name, Note });
  return command(ctx, input, [...empty.map((month) => close(month, ctx.id(), `Empty, closed with ${period}`)), close(period, id, input.note)], { id, period, empty });
}

/** { period, note }: the latest closed month first, so that no closed month follows an open one. */
export async function reopenMonth(store, input, ctx) {
  const note = needText(input.note ?? input.reason, 'Write why the month is reopened.', 'note');
  const { closes } = await periodsOf(store);
  const close = closes.find((entry) => entry.data.Period === input.period);
  if (!close) fail(`The month ${input.period ?? ''} is not closed.`, 'period');
  const later = closes.map((entry) => entry.data.Period).sort(compare).at(-1);
  if (later > input.period) fail(`Reopen ${later} first.`, 'period');
  return command(ctx, input, [transition(close.id, 'Reopen', { Note: note })], { id: close.id, period: input.period });
}

const endOf = (year) => `${year}-12-31`;

/** What each income and expense account still holds at the end of a year, with everything before it: [{ fund, code, balance }]. */
function leftAt({ accounts, entries }, year) {
  const sums = sumLines(
    [...linesOf(entries, { to: endOf(year) })].filter(({ line }) => isIncomeOrExpense(accounts.get(line.Account))),
    ({ line }) => JSON.stringify([line.Fund ?? '', line.Account]),
  );
  return [...sums].map(([key, sum]) => { const [fund, code] = JSON.parse(key); return { fund, code, balance: net(sum) }; })
    .filter(({ balance }) => !balance.isZero()).sort((a, b) => compare(a.fund, b.fund) || compare(a.code, b.code));
}

const firstOpenYear = (ledger, before) => [...new Set(ledger.entries.map(({ data }) => Number(data.BusinessDate.slice(0, 4))))].sort((a, b) => a - b)
  .find((year) => year < before && leftAt(ledger, year).length > 0) ?? null;

/** The earliest year that is over and whose income and expenses are not in retained earnings yet, or null. */
export const yearToClose = async (store, ctx) => firstOpenYear(await loadLedger(store), Number(ctx.businessDate.slice(0, 4)));

/**
 * { year }: brings every income and expense account to zero at the end of the year, against retained earnings.
 * Run again after a late entry it posts only what is left, and it refuses when nothing is.
 */
export async function closeYear(store, input, ctx) {
  const year = String(input.year ?? '');
  if (!/^[0-9]{4}$/.test(year)) fail('Choose the year to close.', 'year');
  const date = endOf(year);
  if (ctx.businessDate <= date) fail(`The year ${year} is not over yet.`, 'year');
  await pastDate(store, { date }, ctx, 'year');
  const ledger = await loadLedger(store);
  const { entries } = ledger;
  if (ledger.capped) fail('There are too many entries to close the year from here.');
  refuseBeforeClosedYear(entries, year, 'year');
  refuseWithoutDay(withoutDay(entries).filter(({ data }) => data.BusinessDate.slice(0, 4) <= year), 'year');
  const earlier = firstOpenYear(ledger, Number(year));
  if (earlier) fail(`Close the year ${earlier} first. Each year is closed before the one after it.`, 'year');

  const open = leftAt(ledger, year);
  if (open.length === 0) fail(`The income and expenses of ${year} are already closed.`, 'year');

  const sourceId = `yearend:${year}`;
  const posted = entries.filter((entry) => entry.data.SourceId === sourceId && !entry.data.Reverses).length;
  const groups = chunksByFund(open);
  const steps = groups.map(({ fund, rows }, index) => {
    const result = rows.reduce((sum, row) => sum.add(row.balance), ZERO);
    const lines = [...rows.map((row) => signedLine(row.code, row.balance.neg(), { Fund: fund })), signedLine(CODES.retainedEarnings, result, { Fund: fund })];
    return journalStep(ctx.id(), { date, key: `${sourceId}:${posted + index + 1}`, origin: 'Closing', sourceId, description: `Closing entry for ${year}${fund ? `, fund ${fund}` : ''}`, lines });
  });
  const netIncome = open.reduce((sum, row) => sum.sub(row.balance), ZERO).toNumber();
  return command(ctx, input, steps, { ids: steps.map((step) => step.id), year, netIncome });
}

function chunksByFund(open) {
  const groups = [];
  for (const row of open) {
    const last = groups.at(-1);
    if (last && last.fund === row.fund && last.rows.length < LINES_PER_ENTRY) last.rows.push(row);
    else groups.push({ fund: row.fund, rows: [row] });
  }
  return groups;
}
