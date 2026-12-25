import { ZERO, amount, money, total } from '../../books/ledger.mjs';

async function load(store, id) {
  const estimate = await store.get(id);
  const [project, items] = await Promise.all([store.get(estimate.data.Project), store.list('estimateItem', { where: { Estimate: id }, state: 'Listed' })]);
  return { estimate, project, items: [...items].sort((a, b) => (a.data.Sort ?? 0) - (b.data.Sort ?? 0)) };
}

/** Rows kept in their divisions, in the order each division first appears. */
function byDivision(rows, sums) {
  const divisions = new Map();
  for (const row of rows) divisions.set(row.division, [...(divisions.get(row.division) ?? []), row]);
  return [...divisions].map(([name, held]) => ({ name, rows: held, ...Object.fromEntries(sums.map((key) => [key, money(total(held.map((row) => row[key])))])) }));
}

const headerOf = ({ id, state, data }, project) => ({
  id, state, number: data.Number ?? '', kind: data.Kind, version: data.Version, title: data.Title, date: data.EstimateDate, validUntil: data.ValidUntil ?? '', terms: data.Terms ?? '',
  project: { id: project.id, name: project.data.Name, number: project.data.Number ?? '', client: project.data.ClientName ?? '', location: project.data.Location ?? '' },
});

/** Each percentage of the amounts it is taken on, for the whole work. The rates are those of the records: with `Stacked` each one is on the running total. */
function stepsOf(direct, { OverheadRate, ContingencyRate, ProfitRate, VatRate, Stacked }) {
  const of = (base, rate) => base.mul(amount(rate)).round(2);
  const overhead = of(direct, OverheadRate);
  const contingency = of(Stacked ? direct.add(overhead) : direct, ContingencyRate);
  const profit = of(Stacked ? direct.add(overhead).add(contingency) : direct, ProfitRate);
  return { direct, overhead, contingency, profit, vat: of(direct.add(overhead).add(contingency).add(profit), VatRate) };
}

/**
 * The bill of quantities with its costs, for the contractor only. The client pays unit prices, each rounded to the centavo and then
 * multiplied by the quantity, so the steps of the whole work miss that total by a little: `rounding` says by how much.
 */
export async function estimateSheet(store, { estimate: id }) {
  const { estimate, project, items } = await load(store, id);
  const rows = items.map(({ id: item, data }) => ({
    id: item, itemNo: data.ItemNo, division: data.Division, description: data.Description, unit: data.Unit, qty: data.Qty,
    material: data.UnitMaterial, labour: data.UnitLabour, equipment: data.UnitEquipment, subcontract: data.UnitSubcontract ?? 0,
    unitDirect: data.UnitDirect, unitOverhead: data.UnitOverhead, unitContingency: data.UnitContingency, unitProfit: data.UnitProfit, unitVat: data.UnitVat, unitPrice: data.UnitPrice,
    direct: data.Budget, amount: data.Amount,
  }));
  const parts = stepsOf(total(rows.map((row) => row.direct)), estimate.data);
  const whole = total(rows.map((row) => row.amount));
  const { OverheadRate, ContingencyRate, ProfitRate, VatRate, Stacked } = estimate.data;
  return {
    ...headerOf(estimate, project), rates: { overhead: OverheadRate, contingency: ContingencyRate, profit: ProfitRate, vat: VatRate, stacked: Boolean(Stacked) },
    divisions: byDivision(rows, ['direct', 'amount']),
    totals: { ...Object.fromEntries(Object.entries(parts).map(([name, value]) => [name, money(value)])), rounding: money(whole.sub(total(Object.values(parts)))), total: money(whole) },
  };
}

/** The same work as the client sees it: quantities and prices, no costs. */
export async function quotation(store, { estimate: id }) {
  const { estimate, project, items } = await load(store, id);
  const rows = items.map(({ data }) => ({ itemNo: data.ItemNo, division: data.Division, description: data.Description, unit: data.Unit, qty: data.Qty, unitPrice: data.UnitPrice, amount: data.Amount }));
  return { ...headerOf(estimate, project), vatRate: estimate.data.VatRate, divisions: byDivision(rows, ['amount']), total: money(total(rows.map((row) => row.amount))) };
}

/** Every version and variation order of a project. */
export async function estimateList(store, { project } = {}) {
  const estimates = await store.list('estimate', project ? { where: { Project: project } } : {});
  const rows = estimates.map(({ id, state, data }) => ({ id, state, project: data.Project, number: data.Number ?? '', kind: data.Kind, version: data.Version, title: data.Title, date: data.EstimateDate, total: data.Total ?? null, reason: data.EndReason ?? '' }));
  return { rows: rows.sort((a, b) => (a.kind === b.kind ? a.version - b.version : a.kind === 'Contract' ? -1 : 1)) };
}

/** The build-ups in use, or with { all: true } every revision. */
export async function unitCostList(store, { all = false } = {}) {
  const entries = await store.list('unitCost', all ? {} : { state: 'Current' });
  const rows = entries.map(({ id, state, data }) => ({
    id, state, code: data.Code, revision: data.Revision, name: data.Name, division: data.Division ?? '', unit: data.Unit, date: data.EffectiveDate ?? '',
    material: data.MaterialCost, labour: data.LabourCost, equipment: data.EquipmentCost, direct: data.DirectCost,
  }));
  return { rows: rows.sort((a, b) => a.code.localeCompare(b.code) || a.revision - b.revision) };
}
