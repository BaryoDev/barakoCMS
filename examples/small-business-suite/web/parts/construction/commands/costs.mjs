// What a project cost. Costs are only added: a mistake is reversed and the right cost posted.
import { ZERO, amount, command, create, dated, dec, fail, find, findProject, needText, numberFrom, openDate, rateFrom, stateText, textOf, vatClaimOn } from './common.mjs';

const KINDS = ['Material', 'Labour', 'Equipment', 'Subcontract', 'Other'];
const SOURCES = ['Cash', 'Bank', 'EWallet', 'Payable', 'Wages', 'Stock'];

async function openProject(store, id) {
  const project = await findProject(store, id);
  if (!['Ongoing', 'Completed'].includes(project.state)) fail(`${stateText(project)}. Costs are posted to an ongoing project.`, 'project');
  return project;
}

async function checkWorkItem(store, project, id) {
  if (!id) return;
  const item = await find(store, 'estimateItem', id, 'Choose a work item of this project.', 'workItem');
  if (item.data.Project !== project.id) fail('This work item is of another project.', 'workItem');
}

/** { project, kind, workItem, description, party, item, qty, unit, rate, vatRate, priceIncludesVat, paidFrom, reference, sourceKey, date } */
export async function addCost(store, input, ctx) {
  const project = await openProject(store, input.project);
  if (!KINDS.includes(input.kind)) fail('Choose the kind of cost.', 'kind');
  if (!SOURCES.includes(input.paidFrom)) fail('Choose how it was paid.', 'paidFrom');
  await checkWorkItem(store, project, input.workItem);
  const date = await openDate(store, input, ctx);
  const [qty, rate] = [numberFrom(input.qty ?? 1, 'qty', 'The quantity'), numberFrom(input.rate, 'rate', 'The rate')];
  if (!qty || qty.cmp(ZERO) <= 0) fail('The quantity must be above zero.', 'qty');
  if (!rate || rate.cmp(ZERO) <= 0) fail('The rate must be above zero.', 'rate');
  const VatRate = rateFrom(input.vatRate, 'vatRate', 'VAT');
  const id = ctx.id();
  const data = {
    Project: project.id, WorkItem: input.workItem, Kind: input.kind, ...dated(date), Description: needText(input.description, 'Write what was bought or done.', 'description'),
    Party: textOf(input.party), Item: input.item, Qty: qty.toNumber(), Unit: textOf(input.unit) || 'lot', Rate: rate.toNumber(), PriceIncludesVat: Boolean(input.priceIncludesVat ?? true),
    VatRate, TaxSetting: VatRate > 0 ? await vatClaimOn(store, date, 'vatRate') : undefined, PaidFrom: input.paidFrom, Reference: input.reference, SourceKey: input.sourceKey,
  };
  const { Cost, InputVat, Paid } = store.preview('projectCost', data);
  return command(ctx, input, [create('projectCost', id, data)], { id, cost: Cost, inputVat: InputVat, paid: Paid });
}

/** { project, date, paidFrom, rows: [{ worker, days, workItem, rate, overtime }] }: each worker at the rate in force that day. */
export async function addLabourDay(store, input, ctx) {
  const project = await openProject(store, input.project);
  const date = await openDate(store, input, ctx);
  const paidFrom = input.paidFrom ?? 'Wages';
  if (!SOURCES.includes(paidFrom) || paidFrom === 'Stock') fail('Choose how the wages are paid.', 'paidFrom');
  const rows = (input.rows ?? []).filter((row) => row.worker);
  if (rows.length === 0) fail('Add at least one worker.', 'rows');
  const times = new Times(store);
  const steps = [];
  for (const row of rows) {
    const worker = await find(store, 'worker', row.worker, 'Choose a worker.', 'rows');
    await checkWorkItem(store, project, row.workItem);
    const days = numberFrom(row.days ?? 1, 'rows', 'The days');
    if (!days || days.cmp(ZERO) <= 0) fail(`Write the days of ${worker.data.Name}.`, 'rows');
    const place = await times.add(worker, { date, days, project: project.id, overtime: Boolean(row.overtime) });
    const rate = numberFrom(row.rate, 'rows', 'The day rate') ?? await rateOn(store, worker, date);
    const work = [worker.data.Name, worker.data.Trade].filter(Boolean).join(', ');
    steps.push(create('projectCost', ctx.id(), {
      Project: project.id, WorkItem: row.workItem, Kind: 'Labour', ...dated(date), Description: row.overtime ? `Overtime: ${work}` : work,
      Party: worker.data.Name, Worker: worker.id, Overtime: row.overtime ? true : undefined, ...place, Qty: days.toNumber(), Unit: 'day', Rate: rate.toNumber(), PaidFrom: paidFrom,
    }));
  }
  const cost = steps.reduce((sum, step) => sum.add(amount(store.preview('projectCost', step.data).Cost)), ZERO);
  return command(ctx, input, steps, { ids: steps.map((step) => step.id), cost: cost.toNumber() });
}

/** The time already written for each worker, day and kind of time. Every row takes the next place in it, so two people cannot write the same day. */
class Times {
  #rows = new Map();

  constructor(store) {
    this.store = store;
  }

  async #of(key) {
    if (!this.#rows.has(key)) this.#rows.set(key, (await this.store.list('projectCost', { where: { TimeKey: key } })).map(({ data }) => data));
    return this.#rows.get(key);
  }

  async add({ id, data: { Name } }, { date, days, project, overtime }) {
    const TimeKey = `${id}|${date}|${overtime ? 'Overtime' : 'Day'}`;
    const rows = await this.#of(TimeKey);
    const sum = (list) => list.reduce((total, row) => total.add(amount(row.Qty)), ZERO);
    if (!overtime && sum(rows).add(days).cmp(dec(1)) > 0) fail(`${Name} would have more than one day on ${date}. Mark the extra time as overtime.`, 'rows');
    if (overtime && sum(rows.filter((row) => row.Project === project)).cmp(ZERO) > 0) fail(`The overtime of ${Name} on ${date} is already written for this project. Take it back first to change it.`, 'rows');
    rows.push({ Project: project, Qty: days.toNumber() });
    return { TimeKey, Place: rows.length };
  }

  /** The place of a row that takes time back. */
  async next(TimeKey) {
    return TimeKey ? { TimeKey, Place: (await this.#of(TimeKey)).length + 1 } : {};
  }
}

async function rateOn(store, worker, date) {
  const rates = (await store.list('workerRate', { where: { Worker: worker.id } })).map(({ data }) => data).filter((data) => data.EffectiveFrom <= date);
  const inForce = rates.sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0];
  return inForce ? dec(inForce.DayRate) : fail(`${worker.data.Name} has no day rate on ${date}.`, 'rows');
}

/** { cost, reason, date } */
export async function reverseCost(store, input, ctx) {
  const { id, data } = await find(store, 'projectCost', input.cost, 'Choose the cost to reverse.', 'cost');
  if (data.Reverses) fail('This is itself a reversal. Post the right cost instead.', 'cost');
  if ((await store.list('projectCost', { where: { Reverses: id } })).length > 0) fail('This cost was already reversed.', 'cost');
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  const date = await openDate(store, input, ctx);
  if (date < data.BusinessDate) fail('The reversal cannot be dated before the cost.', 'date');
  const reversal = ctx.id();
  const { Amount, InputVat, Cost, Paid, SourceKey, ...kept } = data;
  const step = create('projectCost', reversal, {
    ...kept, ...await new Times(store).next(data.TimeKey), ...dated(date), Qty: dec(data.Qty).neg().toNumber(), Reverses: id,
    Description: `Reversal of ${data.Description}: ${reason}`,
  });
  return command(ctx, input, [step], { id: reversal });
}
