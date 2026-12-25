// What each delivery and each return comes to. It is the sum of its lines, and in ten years there are more lines than anybody can read at once. So the sums
// are kept in pieces, one for each time they are kept, and only the lines after the last piece are added up again.
import { ZERO, addDays, dec, listAll } from './commands/common.mjs';
import { countOf, whole } from '../../engine/whole.mjs';
import { ONCE, keep, keptPieces, mayKeep, undisturbed } from '../shared/kept.mjs';

const KEPT = 'receiptTotals';
const countIn = (store) => async ({ after, until }) => countOf(store, 'receiptLine', { BusinessDate: { ...(after && { gt: after }), lte: until } });

function addUp(lines, totals = new Map()) {
  for (const line of lines) totals.set(line.Receipt, (totals.get(line.Receipt) ?? ZERO).add(line.LineTotal));
  return totals;
}

/** The total of every receipt, exact: Map of its id to the amount. When a supplier is named, those of others may be missing. */
export async function receiptTotals(store, supplier) {
  const mine = supplier ? { Supplier: supplier } : {};
  const fromPieces = async () => {
    const { until, rows } = await keptPieces(store, KEPT, countIn(store));
    const lines = await listAll(store, 'receiptLine', { where: { ...mine, ...(until && { BusinessDate: { gte: addDays(until, 1) } }) } });
    return addUp(lines, new Map(rows.map((row) => [row.Receipt, dec(row.Total)])));
  };
  return await undisturbed(() => countOf(store, 'receiptLine'), fromPieces) ?? addUp(await listAll(store, 'receiptLine', { where: mine }));
}

/** Keeps the totals up to the end of a day, unless that is done. True when they were kept now. */
export async function keepReceiptTotals(store, ctx, until) {
  if (!mayKeep(store) || !store.definition('receiptLine') || !store.can('read', 'receiptLine')) return false;
  const sum = await undisturbed(() => countIn(store)({ until }), async () => {
    const { until: after } = await keptPieces(store, KEPT, countIn(store), { rows: false });
    const entries = after >= until ? 0 : await countIn(store)({ after, until });
    const where = { BusinessDate: { ...(after && { gte: addDays(after, 1) }), lte: until } };
    return { counts: { after, entries }, lines: entries === 0 ? [] : (await whole(store, 'receiptLine', { where }, { most: ONCE })).map(({ data }) => data) };
  });
  if (!sum || sum.counts.entries === 0) return false;
  return keep(store, ctx, { of: KEPT, until, counts: sum.counts, rows: [...addUp(sum.lines)].map(([Receipt, total]) => ({ Receipt, Total: total.toNumber() })) });
}
