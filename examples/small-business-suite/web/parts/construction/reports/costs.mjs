import { ZERO, amount, compare, money, total } from '../../books/ledger.mjs';
import { dayAmounts, leftToPost, sourceOf } from '../commands/post-day.mjs';
import { contractItems, entriesOf, overpaidOf, percentsOf, positionOf } from '../position.mjs';
import { plainPosition } from './billing.mjs';

const KINDS = ['Material', 'Labour', 'Equipment', 'Subcontract', 'Other'];
const fits = ({ data }, { from, to, kind, workItem }) => (!from || data.BusinessDate >= from) && (!to || data.BusinessDate <= to) && (!kind || data.Kind === kind) && (!workItem || data.WorkItem === workItem);
const costsOf = async (store, project, filter = {}) => {
  const all = await store.list('projectCost', project ? { where: { Project: project } } : {});
  return Object.assign(all.filter((entry) => fits(entry, filter)), { incomplete: Boolean(all.capped) });
};
const sumOf = (entries, field = 'Cost') => entries.reduce((sum, { data }) => sum.add(amount(data[field])), ZERO);
const byKind = (entries) => Object.fromEntries(KINDS.map((kind) => [kind, money(sumOf(entries.filter(({ data }) => data.Kind === kind)))]));

/**
 * Budget against actual cost by work item, both without the VAT that can be claimed. `hasVat` says whether there was any. `earned` is the budget times the percent billed; above the
 * actual cost the item is under budget so far. Costs posted to no work item stand apart in `unassigned`.
 */
export async function budgetVsActual(store, { project, to }) {
  const [items, costs, entries] = await Promise.all([contractItems(store, project), costsOf(store, project, { to }), entriesOf(store, project)]);
  const percents = percentsOf(entries.filter(({ data }) => !to || data.BusinessDate <= to));
  const rows = items.map(({ id, data }) => {
    const own = costs.filter((cost) => cost.data.WorkItem === id);
    const [budget, actual] = [amount(data.Budget), sumOf(own)];
    const percent = percents.get(id) ?? 0;
    const earned = budget.mul(amount(percent)).div(amount(100)).round(2);
    return {
      id, itemNo: data.ItemNo, division: data.Division, description: data.Description,
      budget: { Material: data.BudgetMaterial, Labour: data.BudgetLabour, Equipment: data.BudgetEquipment, Subcontract: data.BudgetSubcontract, Other: 0, total: money(budget) },
      actual: { ...byKind(own), total: money(actual) }, percent, earned: money(earned), variance: money(earned.sub(actual)), left: money(budget.sub(actual)),
    };
  });
  const known = new Set(items.map((item) => item.id));
  const loose = costs.filter((cost) => !known.has(cost.data.WorkItem));
  const [budget, earned, actual] = [total(rows.map((row) => row.budget.total)), total(rows.map((row) => row.earned)), sumOf(costs)];
  return {
    rows, unassigned: { ...byKind(loose), total: money(sumOf(loose)) }, hasVat: costs.some(({ data }) => data.InputVat) || entries.some(({ data }) => data.Vat),
    totals: { budget: money(budget), earned: money(earned), actual: money(actual), variance: money(earned.sub(actual)), left: money(budget.sub(actual)) }, capped: costs.incomplete || entries.incomplete,
  };
}

/** Every cost of a project, or of all of them, oldest first. */
export async function costLedger(store, { project, ...filter }) {
  const costs = await costsOf(store, project, filter);
  const reversed = new Set(costs.map(({ data }) => data.Reverses).filter(Boolean));
  const rows = costs.sort((a, b) => compare(a.data.BusinessDate, b.data.BusinessDate) || compare(a.createdAt, b.createdAt)).map(({ id, data }) => ({
    id, project: data.Project, date: data.BusinessDate, kind: data.Kind, workItem: data.WorkItem ?? '', description: data.Description, party: data.Party ?? '', qty: data.Qty, unit: data.Unit, rate: data.Rate,
    cost: data.Cost, inputVat: data.InputVat, paid: data.Paid, paidFrom: data.PaidFrom, reference: data.Reference ?? '', enteredBy: data.EnteredBy ?? '', isReversal: Boolean(data.Reverses), isReversed: reversed.has(id),
  }));
  return { rows, byKind: byKind(costs), totals: { cost: money(sumOf(costs)), inputVat: money(sumOf(costs, 'InputVat')), paid: money(sumOf(costs, 'Paid')) }, capped: costs.incomplete };
}

/** Days and wages of each worker. */
export async function labourSummary(store, { project, from, to } = {}) {
  const costs = await costsOf(store, project, { from, to, kind: 'Labour' });
  const workers = new Map();
  for (const { data } of costs) {
    const key = data.Worker ?? data.Party ?? '';
    const held = workers.get(key) ?? { worker: data.Worker ?? '', name: data.Party ?? data.Description, days: ZERO, overtime: ZERO, wages: ZERO };
    const field = data.Overtime ? 'overtime' : 'days';
    workers.set(key, { ...held, [field]: held[field].add(amount(data.Qty)), wages: held.wages.add(amount(data.Cost)) });
  }
  const rows = [...workers.values()].map((row) => ({ ...row, days: row.days.toNumber(), overtime: row.overtime.toNumber(), wages: money(row.wages) })).sort((a, b) => compare(a.name, b.name));
  return { rows, total: money(sumOf(costs)), capped: costs.incomplete };
}

/** One project in a page: contract, billing, cost and what is left of each. */
export async function projectSummary(store, { project: id }) {
  const [project, entries, costs, items] = await Promise.all([store.get(id), entriesOf(store, id), costsOf(store, id), contractItems(store, id)]);
  return { ...summary(project, entries, costs, items), capped: entries.incomplete || costs.incomplete };
}

function summary({ id, state, data }, entries, costs, items) {
  const position = positionOf(entries);
  const [budget, cost] = [items.reduce((sum, item) => sum.add(amount(item.data.Budget)), ZERO), sumOf(costs)];
  return {
    id, state, number: data.Number ?? '', name: data.Name, client: data.ClientName ?? '', location: data.Location ?? '', startDate: data.StartDate ?? '', targetDate: data.TargetDate ?? '', completedOn: data.CompletedOn ?? '',
    position: plainPosition(position), unbilled: money(position.contract.sub(position.billed)), overpaid: money(overpaidOf(position, state)), budget: money(budget), cost: money(cost), costByKind: byKind(costs), incomeSoFar: money(position.income), marginSoFar: money(position.income.sub(cost)),
    percentBilled: position.contract.isZero() ? 0 : money(position.billed.mul(amount(100)).div(position.contract)),
  };
}

export async function projectList(store) {
  const [projects, entries, costs, items] = await Promise.all([store.list('project'), entriesOf(store), costsOf(store), store.list('estimateItem', { state: 'Listed' })]);
  const accepted = new Set((await store.list('estimate', { state: 'Accepted' })).map((entry) => entry.id));
  const own = (rows, id) => rows.filter(({ data }) => data.Project === id);
  const rows = projects.map((project) => summary(project, own(entries, project.id), own(costs, project.id), own(items, project.id).filter(({ data }) => accepted.has(data.Estimate))));
  return { rows: rows.sort((a, b) => compare(a.number, b.number)), capped: Boolean(projects.capped || items.capped) || entries.incomplete || costs.incomplete };
}

/** The days whose billings, collections and costs are not fully in the books yet. */
export async function daysToPost(store, { to } = {}) {
  const [entries, costs, journals] = await Promise.all([entriesOf(store), costsOf(store, null, { to }), store.list('journal', { where: { Origin: 'Project' } })]);
  const days = [...new Set([...entries, ...costs].map(({ data }) => data.BusinessDate))].filter((day) => !to || day <= to).sort(compare);
  const on = (rows, day) => rows.filter(({ data }) => data.BusinessDate === day);
  const rows = days.filter((day) => leftToPost(dayAmounts(on(entries, day), on(costs, day)), journals.filter(({ data }) => data.SourceId === sourceOf(day))).length > 0);
  return { rows, capped: entries.incomplete || costs.incomplete || Boolean(journals.capped) };
}
