import { whole } from '../../../engine/whole.mjs';
import { ZERO, amount, compare, money } from '../../books/ledger.mjs';
import { daysBetween } from '../../../shell/dates.mjs';
import { entriesOf, percentsOf, positionOf, standing } from '../position.mjs';

export const plainPosition = (position) => Object.fromEntries(Object.entries(position).map(([name, value]) => [name, money(value)]));

/** Every entry between contractor and client, with what is owed after each. */
export async function contractLedger(store, { project }) {
  const entries = await entriesOf(store, project);
  const cancelled = new Map(entries.filter(({ data }) => data.Cancels).map(({ id, data }) => [data.Cancels, id]));
  const ways = entries.some(({ data }) => data.Method) && store.can('read', 'payMethod') ? new Map((await store.list('payMethod')).map(({ id, data }) => [id, data.Name])) : new Map();
  let owed = ZERO;
  const rows = entries.map(({ id, data }) => {
    owed = owed.add(amount(data.Receivable));
    return {
      id, number: data.Number ?? '', seq: data.Seq, date: data.BusinessDate, kind: data.Kind, description: data.Description, contractChange: data.ContractChange ?? 0,
      gross: data.Gross, vat: data.Vat, retention: data.Retention, recovery: data.Recovery ?? 0, netBilled: data.NetBilled, collected: data.Collected ?? 0, withheld: data.Withheld ?? 0,
      method: data.MethodKind ?? '', methodName: ways.get(data.Method) ?? '', reference: data.Reference ?? '', owed: money(owed), cancelledBy: cancelled.get(id) ?? '', cancels: data.Cancels ?? '',
    };
  });
  return { rows, totals: plainPosition(positionOf(entries)) };
}

/** One billing as it goes to the client: work done before, this time and to date, then what is held back. Not an official receipt. */
export async function billingStatement(store, { entry: id }) {
  const entry = await store.get(id);
  const { data } = entry;
  const [project, all] = await Promise.all([store.get(data.Project), entriesOf(store, data.Project)]);
  const earlier = all.filter((other) => other.data.Seq < data.Seq);
  const before = percentsOf(earlier);
  const position = positionOf([...earlier, entry]);
  const items = await Promise.all((data.Progress ?? []).map(async (line) => {
    const { data: item } = await store.get(line.Item);
    const was = amount(line.Base).mul(amount(before.get(line.Item))).div(amount(100)).round(2);
    return {
      id: line.Item, itemNo: item.ItemNo, division: item.Division, description: item.Description, contractAmount: line.Base, percentBefore: before.get(line.Item) ?? 0, percent: line.Percent,
      before: money(was), thisBilling: money(amount(line.Amount).sub(was)), toDate: line.Amount,
    };
  }));
  return {
    id, number: data.Number ?? '', date: data.BusinessDate, kind: data.Kind, description: data.Description,
    project: { id: project.id, name: project.data.Name, client: project.data.ClientName ?? '', location: project.data.Location ?? '' },
    contract: money(position.contract), items, toDate: data.GrossToDate ?? 0, previous: data.PreviousGross ?? 0, gross: data.Gross, vat: data.Vat, netOfVat: data.Income,
    retentionRate: data.RetentionRate ?? 0, retention: data.Retention, recovery: data.Recovery ?? 0, advance: data.Advance ?? 0, release: data.Release ?? 0, netBilled: data.NetBilled,
    percentOfContract: position.contract.isZero() ? 0 : money(position.billed.mul(amount(100)).div(position.contract)),
    retentionHeld: money(position.retentionHeld), advanceLeft: money(position.advanceLeft), note: 'Not an official receipt.',
  };
}

/** What each client owes, with the age of the oldest billing not fully paid. Collections pay the oldest billing first. */
export async function receivables(store, { date }) {
  const [projects, all] = await Promise.all([whole(store, 'project'), entriesOf(store)]);
  const rows = [];
  for (const project of projects) {
    const entries = all.filter(({ data }) => data.Project === project.id && data.BusinessDate <= date);
    const { owed, retentionHeld } = positionOf(entries);
    if (owed.isZero() && retentionHeld.isZero()) continue;
    const oldest = oldestUnpaid(entries);
    rows.push({
      project: project.id, name: project.data.Name, client: project.data.ClientName ?? '', owed: money(owed), retentionHeld: money(retentionHeld),
      since: oldest ?? '', days: oldest ? daysBetween(oldest, date) : 0,
    });
  }
  const sum = (field) => money(rows.reduce((value, row) => value.add(amount(row[field])), ZERO));
  return { date, rows: rows.sort((a, b) => compare(b.days, a.days)), totals: { owed: sum('owed'), retentionHeld: sum('retentionHeld') } };
}

function oldestUnpaid(entries) {
  const kept = standing(entries);
  let paid = kept.reduce((sum, { data }) => sum.add(amount(data.Collected)).add(amount(data.Withheld)), ZERO);
  for (const { data } of kept) {
    const billed = amount(data.NetBilled);
    if (billed.cmp(ZERO) <= 0) continue;
    if (paid.cmp(billed) < 0) return data.BusinessDate;
    paid = paid.sub(billed);
  }
  return null;
}
