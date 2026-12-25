// The days of every part that still have something to put in the books, and the one command that puts a day in.
import { CommandError } from '../../../engine/errors.mjs';
import { dec, eachDay } from '../../../shell/kit.mjs';
import { compare, linesOf, monthOf, sumLines } from '../ledger.mjs';
import { RangeView } from '../range.mjs';
import { onDrawer } from '../../shared/turns.mjs';

// `reads` is the kind of entry a business has when it uses the part. Projects can say by themselves which days are left.
const SOURCES = [
  { part: 'hotel', title: 'Hotel', reads: 'folioLine', load: () => import('../../hotel/commands/posting.mjs') },
  { part: 'pos', title: 'Till', reads: 'saleLine', load: () => import('../../pos/posting.mjs') },
  { part: 'inventory', title: 'Stock', reads: 'stockMove', load: () => import('../../inventory/posting.mjs') },
  {
    part: 'construction', title: 'Projects', reads: 'projectEntry', load: () => import('../../construction/commands/post-day.mjs'),
    days: async (store, range) => (await (await import('../../construction/reports/costs.mjs')).daysToPost(store, range)).rows,
  },
];
const AT_ONCE = 4;

export const sourcesOf = (store, { tenant }) => SOURCES.filter(({ part, reads }) => store.definition(reads) && (!tenant?.parts || tenant.parts.includes(part)));

/** What each part would post for a day now: [{ part, title, lines, total, problem }], empty when the books already hold it. With a `problem` it cannot be posted. */
export async function draftDay(store, date, ctx, sources = sourcesOf(store, ctx)) {
  const found = [];
  for (const { part, title, load } of sources) {
    const { steps, result } = await (await load()).postDay(store, { date, look: true }, ctx);
    for (const { data } of steps) found.push({ part, title, lines: data.Lines, total: data.Lines.reduce((sum, line) => sum.add(dec(line.Debit)), dec(0)).toNumber(), problem: result.problem ?? '' });
  }
  return found;
}

/** { date }: the day of every part in one step, all of it or none. Nothing new gives no steps, which is not a fault. */
export const postWholeDay = onDrawer(async (store, { date }, ctx) => {
  if (date > ctx.businessDate) throw new CommandError('This day is still to come.', { field: 'date' });
  const steps = [];
  const parts = [];
  const warnings = [];
  for (const { title, load } of sourcesOf(store, ctx)) {
    const { steps: more, result } = await (await load()).postDay(store, { date }, ctx);
    if (more.length > 0) parts.push(title);
    steps.push(...more);
    warnings.push(...(result?.warnings ?? []));
  }
  return { steps, key: ctx.id(), result: { date, parts, entries: steps.length, warnings } };
});

/** The days from one date to another that are not fully in the books, oldest first. A day with `closed` is in a closed month, which has to be reopened before it can be posted. */
export async function daysLeft(store, { from, to }, ctx) {
  const closed = new Set((await store.list('periodClose', { state: 'Closed' })).map(({ data }) => data.Period));
  const last = to < ctx.businessDate ? to : ctx.businessDate;
  const days = eachDay(from, last);
  const view = new RangeView(store, { from, to: last });
  const sources = await Promise.all(sourcesOf(store, ctx).map(async (source) => ({ ...source, only: source.days && new Set(await source.days(store, { from, to: last })) })));
  const rows = [];
  for (let at = 0; at < days.length; at += AT_ONCE) {
    rows.push(...await Promise.all(days.slice(at, at + AT_ONCE).map(async (date) => {
      const found = await draftDay(view, date, ctx, sources.filter((source) => !source.only || source.only.has(date)));
      return { date, closed: closed.has(monthOf(date)), parts: found.map((entry) => (entry.problem ? `${entry.title} (name not found)` : entry.title)), total: found.reduce((sum, entry) => sum.add(dec(entry.total)), dec(0)).toNumber() };
    })));
  }
  return rows.filter((row) => row.parts.length > 0);
}

/** The lines of a draft added up by account, for a look before posting. */
export function draftLines(draft, nameOf) {
  const sums = sumLines(linesOf(draft.map(({ lines }) => ({ data: { Lines: lines } }))));
  return [...sums].sort(([a], [b]) => compare(a, b)).map(([code, { debit, credit }]) => ({ code, account: nameOf(code), debit: debit.isZero() ? null : debit.toNumber(), credit: credit.isZero() ? null : credit.toNumber() }));
}
