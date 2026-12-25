// What every project has cost, by kind. The costs of ten years are more than anybody can read at once, so the sums at the end of a month are kept, and
// only what was entered for later days is added to them.
import { countOf, whole } from '../../../engine/whole.mjs';
import { ONCE, fromNearest, keepSum, mayKeep } from '../../shared/kept.mjs';
import { ZERO, amount } from '../../books/ledger.mjs';

const KEPT = 'projectCosts';
const LAST_DAY = '9999-12-31';

const countsUntil = (store) => async (until) => ({ entries: await countOf(store, 'projectCost', { BusinessDate: { lte: until } }) });
const keyOf = (project, kind) => JSON.stringify([project, kind]);

function addUp(entries, sums) {
  for (const { data } of entries) sums.set(keyOf(data.Project, data.Kind), (sums.get(keyOf(data.Project, data.Kind)) ?? ZERO).add(amount(data.Cost)));
  return sums;
}

const sumsAt = (store, until, most) => fromNearest(store, KEPT, until, countsUntil(store), async (kept) => {
  const sums = new Map((kept?.rows ?? []).map((row) => [keyOf(row.Project, row.Kind), amount(row.Cost)]));
  if (kept?.until === until) return sums;
  const days = { ...(kept && { gt: kept.until }), ...(until < LAST_DAY && { lte: until }) };
  return addUp(await whole(store, 'projectCost', Object.keys(days).length > 0 ? { where: { BusinessDate: days } } : {}, { most }), sums);
}, { before: true });

/** [{ project, kind, cost }] of every project until now. */
export async function costSums(store) {
  return [...await sumsAt(store, LAST_DAY)].map(([key, cost]) => { const [project, kind] = JSON.parse(key); return { project, kind, cost }; });
}

/** Keeps the sums at the end of a day, unless that is done. True when they were kept now. */
export async function keepProjectCosts(store, ctx, until) {
  if (!mayKeep(store) || !store.definition('projectCost') || !store.can('read', 'projectCost')) return false;
  const read = async () => [...await sumsAt(store, until, ONCE)].map(([key, cost]) => { const [Project, Kind] = JSON.parse(key); return { Project, Kind, Cost: cost.toNumber() }; });
  return keepSum(store, ctx, { of: KEPT, until, countsNow: countsUntil(store), read });
}
