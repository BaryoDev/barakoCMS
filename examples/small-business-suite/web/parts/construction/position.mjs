// Where a project stands with its client, worked out from its entries: contract, billed, held, recovered, owed.
import { ZERO, amount } from '../books/ledger.mjs';

export const EMPTY_POSITION = Object.freeze({
  contract: ZERO, billed: ZERO, vat: ZERO, income: ZERO, retained: ZERO, released: ZERO, retentionHeld: ZERO,
  advance: ZERO, recovered: ZERO, advanceLeft: ZERO, collected: ZERO, withheld: ZERO, owed: ZERO,
});

export async function entriesOf(store, project) {
  const entries = await store.list('projectEntry', project ? { where: { Project: project } } : {});
  const sorted = [...entries].sort((a, b) => a.data.Seq - b.data.Seq);
  return Object.assign(sorted, { incomplete: Boolean(entries.capped) });
}

export function positionOf(entries) {
  const sum = (field) => entries.reduce((total, { data }) => total.add(amount(data[field])), ZERO);
  const position = {
    contract: sum('ContractChange'), billed: sum('Gross'), vat: sum('Vat'), income: sum('Income'), retained: sum('Retention'), released: sum('Release'),
    advance: sum('Advance'), recovered: sum('Recovery'), collected: sum('Collected'), withheld: sum('Withheld'), owed: sum('Receivable'),
  };
  return { ...position, retentionHeld: position.retained.sub(position.released), advanceLeft: position.advance.sub(position.recovered) };
}

/** The entries that still count: neither a cancelling entry nor one that was cancelled. */
export function standing(entries) {
  const cancelled = new Set(entries.map(({ data }) => data.Cancels).filter(Boolean));
  return entries.filter((entry) => !entry.data.Cancels && !cancelled.has(entry.id));
}

/** The last percent billed of each work item, by the item's id. */
export function percentsOf(entries) {
  const last = standing(entries).filter(({ data }) => data.Kind === 'Progress').at(-1);
  return new Map((last?.data.Progress ?? []).map((line) => [line.Item, line.Percent]));
}

/** The work items of a project's contract and approved variations, in the order they are listed. */
export async function contractItems(store, project) {
  const [estimates, items] = await Promise.all([
    store.list('estimate', { where: { Project: project }, state: 'Accepted' }), store.list('estimateItem', { where: { Project: project }, state: 'Listed' }),
  ]);
  const rank = new Map(estimates.map(({ id, data }) => [id, (data.Kind === 'Contract' ? 0 : 1000) + data.Version]));
  const kept = items.filter(({ data }) => rank.has(data.Estimate));
  return kept.sort((a, b) => rank.get(a.data.Estimate) - rank.get(b.data.Estimate) || (a.data.Sort ?? 0) - (b.data.Sort ?? 0));
}
