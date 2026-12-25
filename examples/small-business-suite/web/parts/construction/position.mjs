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

/** Everything asked from the client until now, paid or not. It never goes above the contract. */
export const askedOf = ({ billed, retentionHeld, advanceLeft }) => billed.sub(retentionHeld).add(advanceLeft);

/**
 * What the client was asked for above the contract, after a variation order that takes work off. The advance still open comes off the work not billed
 * yet and off the retention, and only what is left after that is given back. When the work is finished, nothing more is billed.
 */
export function overpaidOf({ contract, billed, retentionHeld, advanceLeft }, state) {
  const toCome = state === 'Completed' ? ZERO : contract.sub(billed);
  return advanceLeft.sub(retentionHeld).sub(toCome).max(ZERO);
}

const BILLINGS = ['Advance', 'Progress', 'Release'];
const nameOf = ({ data }) => `${data.Number ?? data.Description} of ${data.BusinessDate}`;
export const namesOf = (entries) => entries.map(nameOf).join(', ');

/** The billings that ask for money, oldest first. A payment goes to the oldest one first. */
const asking = (entries) => standing(entries).filter(({ data }) => BILLINGS.includes(data.Kind) && amount(data.NetBilled).cmp(ZERO) > 0);

/** The newest billing that a payment reaches when `left` is still owed after it. */
export function newestPaid(entries, left) {
  let unpaid = left;
  for (const billing of asking(entries).reverse()) {
    if (unpaid.cmp(amount(billing.data.NetBilled)) < 0) return billing;
    unpaid = unpaid.sub(amount(billing.data.NetBilled));
  }
  return null;
}

/** The payments to cancel before this billing can be cancelled: those made for it, and as many of the newest as keep the rest from being paid twice. */
export function paymentsOf(entries, billing, owed) {
  let short = amount(billing.data.NetBilled).sub(owed);
  const payments = standing(entries).filter(({ data }) => data.Kind === 'Collection').reverse();
  return payments.filter(({ data }) => {
    const isIn = data.Pays === billing.id || short.cmp(ZERO) > 0;
    if (isIn) short = short.sub(amount(data.Collected)).sub(amount(data.Withheld));
    return isIn;
  });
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
