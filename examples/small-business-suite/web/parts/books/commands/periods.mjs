// Closing and reopening a month, and closing a year's income and expenses into retained earnings.
import { CODES } from '../chart.mjs';
import { isIncomeOrExpense, linesOf, loadLedger, net, sumLines } from '../ledger.mjs';
import { ZERO, command, compare, create, fail, monthOf, needText, openDate, transition } from './common.mjs';
import { journalStep, signedLine } from './entries.mjs';

const MONTH = /^[0-9]{4}-(0[1-9]|1[0-2])$/;
const LINES_PER_ENTRY = 199;

async function periodsOf(store) {
  const [closes, { entries }] = await Promise.all([store.list('periodClose', { state: 'Closed' }), loadLedger(store)]);
  return { closes, closed: new Set(closes.map((entry) => entry.data.Period)), used: [...new Set(entries.map((entry) => entry.data.Period))].sort(compare) };
}

/** { period: 'YYYY-MM', note }: after this the month takes no entry. An open shift could still sell into it, so there may be none. */
export async function closeMonth(store, input, ctx) {
  const { period } = input;
  if (!MONTH.test(period ?? '')) fail('Choose the month to close.', 'period');
  if (period >= monthOf(ctx.businessDate)) fail(`The month ${period} is not over yet.`, 'period');
  const { closed, used } = await periodsOf(store);
  if (closed.has(period)) fail(`The month ${period} is already closed.`, 'period');
  const earlier = used.find((month) => month < period && !closed.has(month));
  if (earlier) fail(`Close ${earlier} first.`, 'period');
  const [open] = (await store.list('shift', { state: 'Open' })).filter(({ data }) => monthOf(data.BusinessDate) === period);
  if (open) fail(`The shift ${open.data.Number ?? ''} of ${open.data.BusinessDate} at ${open.data.Drawer} is still open. Close it first.`, 'period');
  const id = ctx.id();
  return command(ctx, input, [create('periodClose', id, { Period: period, ClosedBy: ctx.user?.name, Note: input.note })], { id, period });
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

/**
 * { year }: brings every income and expense account to zero at the end of the year, against retained earnings.
 * Run again after a late entry it posts only what is left, and it refuses when nothing is.
 */
export async function closeYear(store, input, ctx) {
  const year = String(input.year ?? '');
  if (!/^[0-9]{4}$/.test(year)) fail('Choose the year to close.', 'year');
  const date = `${year}-12-31`;
  if (ctx.businessDate <= date) fail(`The year ${year} is not over yet.`, 'year');
  await openDate(store, { date }, ctx, 'year');
  const { accounts, entries, capped } = await loadLedger(store);
  if (capped) fail('There are too many entries to close the year from here.');

  const sums = sumLines(
    [...linesOf(entries, { to: date })].filter(({ line }) => isIncomeOrExpense(accounts.get(line.Account))),
    ({ line }) => JSON.stringify([line.Fund ?? '', line.Account]),
  );
  const open = [...sums].map(([key, sum]) => { const [fund, code] = JSON.parse(key); return { fund, code, balance: net(sum) }; })
    .filter(({ balance }) => !balance.isZero()).sort((a, b) => compare(a.fund, b.fund) || compare(a.code, b.code));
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
