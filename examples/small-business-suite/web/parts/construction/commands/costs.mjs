// What a project cost. Costs are only added: a mistake is reversed and the right cost posted.
import { addDays, today, showDate } from '../../../shell/dates.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { supplierBills } from '../../inventory/payables.mjs';
import { approvalFor } from '../../shared/approval.mjs';
import { VAT_FIRST, ZERO, amount, command, create, dated, dec, drawerFor, fail, find, findProject, needText, numberFrom, pastDate, rateFrom, stateText, textOf, undoDate, vatClaimOn } from './common.mjs';

const KINDS = ['Material', 'Labour', 'Equipment', 'Subcontract', 'Other'];
const SOURCES = ['Cash', 'Bank', 'EWallet', 'Payable', 'Wages', 'Stock'];

async function openProject(store, id) {
  const project = await findProject(store, id);
  if (!['Ongoing', 'Completed'].includes(project.state)) fail(`${stateText(project)}. Costs are posted to an ongoing project.`, 'project');
  return project;
}

const OFFICE = ['Owner', 'Supervisor', 'Bookkeeper'];
const PAID_NOW = ['Cash', 'Bank', 'EWallet'];
const USUAL_LIMIT = 1000;
const isOffice = async (store, ctx) => OFFICE.includes((await staffOf(store, ctx))?.Position);

/** A cost belongs to the days of its job: not before it started, and not to a day that is still to come. */
async function costDate(store, input, ctx, project) {
  const date = await pastDate(store, input, ctx);
  const { ContractDate, StartDate } = project.data;
  const start = StartDate && StartDate < ContractDate ? StartDate : ContractDate;
  // A contract signed with a wrong year cannot be signed again, and its costs must go on.
  if (date < start && ContractDate <= today(ctx.now)) fail(`${project.data.Name} started on ${showDate(start)}. A cost is not dated before that.`, 'date');
  return date;
}

/**
 * What this person may still pay at once for projects today without an approval: { limit, paid, left }, or null when there is no limit. It is the limit of
 * the cash vouchers, and all of today counts together. The server holds the same rule.
 */
export async function costRoom(store, ctx) {
  if (await isOffice(store, ctx)) return null;
  const [[business], own] = await Promise.all([store.list('business'), store.list('projectCost', { where: { ClerkDay: `${ctx.user?.id}|${today(ctx.now)}` } })]);
  const limit = dec(business?.data.VoucherLimit ?? USUAL_LIMIT);
  const paid = own.reduce((sum, { data }) => sum.add(amount(data.Paid)), ZERO);
  return { limit, paid, left: limit.sub(paid).max(ZERO) };
}

/** The step that approves these costs, or null when nobody has to. */
async function approvalOf(store, input, ctx, { project, paidFrom, costs, reason }) {
  const room = PAID_NOW.includes(paidFrom) ? await costRoom(store, ctx) : null;
  const whole = costs.reduce((sum, data) => sum.add(amount(store.preview('projectCost', data).Paid)), ZERO);
  if (!room || whole.cmp(room.left) <= 0) return null;
  const { approve } = await approvalFor(store, input, ctx, `Paying more than PHP ${room.limit.toFixed(2)} for projects in a day`);
  return approve({ action: 'ProjectCost', subject: project.id, amount: whole, reason: textOf(input.approvalReason) || reason });
}

/** What the goods of one stock movement cost: the same goods and the same value. A price of one that does not come out even is written as one lot. */
async function fromStock(store, input, project) {
  const { data } = await find(store, 'stockMove', input.stockMove, 'Take the goods out of the stock for this project first, then choose that movement.', 'stockMove');
  if (data.Kind !== 'Issue' || data.SourceId !== project.id) fail('These goods were not taken out of the stock for this project.', 'stockMove');
  const { data: item } = await store.get(data.Item);
  const [qty, value] = [dec(data.StockQty).neg(), amount(data.StockValue).neg()];
  if (value.isZero()) fail(`${item.Name} has no value in the stock, so it costs the project nothing.`, 'stockMove');
  const rate = value.div(qty).round(4);
  const isEven = rate.mul(qty).round(2).eq(value);
  return {
    StockMove: input.stockMove, Item: data.Item, Description: textOf(input.description) || (isEven ? item.Name : `${item.Name}, ${qty} ${item.Unit ?? ''}`.trim()),
    ...(isEven ? { Qty: qty.toNumber(), Unit: item.Unit ?? 'pc', Rate: rate.toNumber() } : { Qty: 1, Unit: 'lot', Rate: value.toNumber() }), PriceIncludesVat: true, VatRate: 0,
  };
}

async function checkWorkItem(store, project, id) {
  if (!id) return;
  const item = await find(store, 'estimateItem', id, 'Choose a work item of this project.', 'workItem');
  if (item.data.Project !== project.id) fail('This work item is of another project.', 'workItem');
}

/** What was bought, from what a person typed: { description, qty, unit, rate, vatRate, priceIncludesVat, item }. */
async function asTyped(store, input, date) {
  const [qty, rate] = [numberFrom(input.qty ?? 1, 'qty', 'The quantity'), numberFrom(input.rate, 'rate', 'The rate')];
  if (!qty || qty.cmp(ZERO) <= 0) fail('The quantity must be above zero.', 'qty');
  if (!rate || rate.cmp(ZERO) <= 0) fail('The rate must be above zero.', 'rate');
  const VatRate = rateFrom(input.vatRate, 'vatRate', 'VAT');
  return {
    Description: needText(input.description, 'Write what was bought or done.', 'description'), Item: input.item, Qty: qty.toNumber(), Unit: textOf(input.unit) || 'lot', Rate: rate.toNumber(),
    PriceIncludesVat: Boolean(input.priceIncludesVat ?? true), VatRate, ...VAT_FIRST, TaxSetting: VatRate > 0 ? await vatClaimOn(store, date, 'vatRate') : undefined,
  };
}

const dueOn = (date, supplier) => addDays(date, supplier.data.TermsDays ?? 0);

/** Who is owed for a cost on account and when it is due. Paid at once, nobody is owed, and a name in words is enough. */
async function owedTo(store, input, date) {
  if (input.paidFrom !== 'Payable') return { Party: textOf(input.party) };
  const supplier = await find(store, 'supplier', input.supplier, 'Choose the supplier who is paid later.', 'supplier');
  return { Party: supplier.data.Name, Supplier: supplier.id, DueDate: dueOn(date, supplier) };
}

/**
 * { project, kind, workItem, description, supplier, party, item, qty, unit, rate, vatRate, priceIncludesVat, paidFrom, reference, sourceKey, date, stockMove, approvedBy, approvalReason }
 * On account it names the `supplier` who is owed, else only a `party` in words. Goods from the stock name the movement that took them out for this project, which says what they are and what they cost.
 */
export async function addCost(store, input, ctx) {
  const project = await openProject(store, input.project);
  if (!KINDS.includes(input.kind)) fail('Choose the kind of cost.', 'kind');
  if (!SOURCES.includes(input.paidFrom)) fail('Choose how it was paid.', 'paidFrom');
  await checkWorkItem(store, project, input.workItem);
  if (input.kind === 'Labour' && !await isOffice(store, ctx)) fail('Post labour by the name of each worker. Only the office may post it without one.', 'kind');
  const date = await costDate(store, input, ctx, project);
  const id = ctx.id();
  const data = {
    Project: project.id, WorkItem: input.workItem, Kind: input.kind, ...dated(date), ...await owedTo(store, input, date), ...await (input.paidFrom === 'Stock' ? fromStock(store, input, project) : asTyped(store, input, date)),
    PaidFrom: input.paidFrom, Reference: input.reference, SourceKey: input.sourceKey, Shift: await drawerFor(store, ctx, { means: input.paidFrom, date }),
  };
  const { Cost, InputVat, Paid } = store.preview('projectCost', data);
  const approval = await approvalOf(store, input, ctx, { project, paidFrom: input.paidFrom, costs: [data], reason: data.Description });
  return command(ctx, input, [...(approval ? [approval] : []), create('projectCost', id, { ...data, Approval: approval?.id })], { id, cost: Cost, inputVat: InputVat, paid: Paid });
}

/** { project, date, paidFrom, rows: [{ worker, days, workItem, rate, overtime }], approvedBy, approvalReason }: each worker at the own rate in force that day. Only the office may give another rate, for overtime. */
export async function addLabourDay(store, input, ctx) {
  const project = await openProject(store, input.project);
  const date = await costDate(store, input, ctx, project);
  const paidFrom = input.paidFrom ?? 'Wages';
  if (!SOURCES.includes(paidFrom) || ['Stock', 'Payable'].includes(paidFrom)) fail('Choose how the wages are paid.', 'paidFrom');
  const rows = (input.rows ?? []).filter((row) => row.worker);
  if (rows.length === 0) fail('Add at least one worker.', 'rows');
  const times = new Times(store);
  const Shift = await drawerFor(store, ctx, { means: paidFrom, date });
  const costs = [];
  for (const row of rows) {
    const worker = await find(store, 'worker', row.worker, 'Choose a worker.', 'rows');
    await checkWorkItem(store, project, row.workItem);
    const days = numberFrom(row.days ?? 1, 'rows', 'The days');
    if (!days || days.cmp(ZERO) <= 0) fail(`Write the days of ${worker.data.Name}.`, 'rows');
    const place = await times.add(worker, { date, days, project: project.id, overtime: Boolean(row.overtime) });
    const { rate, DayRate } = await payOf(store, ctx, { worker, date, row });
    const work = [worker.data.Name, worker.data.Trade].filter(Boolean).join(', ');
    costs.push({
      Project: project.id, WorkItem: row.workItem, Kind: 'Labour', ...dated(date), Description: row.overtime ? `Overtime: ${work}` : work,
      Party: worker.data.Name, Worker: worker.id, Overtime: row.overtime ? true : undefined, ...place, Qty: days.toNumber(), Unit: 'day', Rate: rate.toNumber(), DayRate, PaidFrom: paidFrom, Shift,
    });
  }
  const cost = costs.reduce((sum, data) => sum.add(amount(store.preview('projectCost', data).Cost)), ZERO);
  const approval = await approvalOf(store, input, ctx, { project, paidFrom, costs, reason: 'Wages paid at the site' });
  const steps = costs.map((data) => create('projectCost', ctx.id(), { ...data, Approval: approval?.id }));
  return command(ctx, input, [...(approval ? [approval] : []), ...steps], { ids: steps.map((step) => step.id), cost: cost.toNumber() });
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
    if (overtime && days.cmp(dec(1)) > 0) fail(`${Name} cannot work more than one day of overtime on ${date}.`, 'rows');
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
  const rates = (await store.list('workerRate', { where: { Worker: worker.id } })).filter(({ data }) => data.EffectiveFrom <= date);
  const inForce = rates.sort((a, b) => (a.data.EffectiveFrom < b.data.EffectiveFrom ? 1 : -1))[0];
  return inForce ? { rate: dec(inForce.data.DayRate), DayRate: inForce.id } : null;
}

async function payOf(store, ctx, { worker, date, row }) {
  const own = await rateOn(store, worker, date);
  const asked = numberFrom(row.rate, 'rows', 'The day rate');
  if (!own && !(row.overtime && asked)) fail(`${worker.data.Name} has no day rate on ${date}.`, 'rows');
  if (!asked || own?.rate.eq(asked)) return own;
  if (!row.overtime) fail(`${worker.data.Name} is paid ${own.rate.toFixed(2)} a day on ${showDate(date)}. Set a new day rate first when it changed.`, 'rows');
  if (!await isOffice(store, ctx)) fail('Only the office gives another rate for overtime.', 'rows');
  return { rate: asked };
}

/** The goods are back in the stock before their cost is taken off the project. */
async function putBack(store, { StockMove, PaidFrom }) {
  if (PaidFrom !== 'Stock' || !StockMove) return undefined;
  const { data } = await store.get(StockMove);
  const back = (await store.list('stockMove', { where: { SourceId: StockMove, Kind: 'IssueBack' } })).find((move) => amount(move.data.StockValue).eq(amount(data.StockValue).neg()));
  return back?.id ?? fail('Put the goods back in the stock first, all of them.', 'cost');
}

/** The place of a reversal in the day of who paid, so that the money it brings back counts for that day again. */
const placeOfClerk = async (store, ClerkDay) => (ClerkDay ? { ClerkDay, ClerkTurn: (await store.list('projectCost', { where: { ClerkDay } })).length + 1 } : {});

/** The office takes back every cost, and everybody else the own ones. A cost of an earlier edition does not say who wrote it. */
export const mayReverse = async (store, ctx, { EnteredBy }) => (Boolean(EnteredBy) && EnteredBy === ctx.user?.id) || isOffice(store, ctx);

/** { cost, reason, date } */
export async function reverseCost(store, input, ctx) {
  const { id, data } = await find(store, 'projectCost', input.cost, 'Choose the cost to reverse.', 'cost');
  if (data.Reverses) fail('This is itself a reversal. Post the right cost instead.', 'cost');
  if ((await store.list('projectCost', { where: { Reverses: id } })).length > 0) fail('This cost was already reversed.', 'cost');
  if (!await mayReverse(store, ctx, data)) fail('This cost was written by somebody else. The bookkeeper, a supervisor or the owner can take it back.', 'cost');
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  const date = await undoDate(store, ctx, data, input.date);
  if (date < data.BusinessDate) fail('The reversal cannot be dated before the cost.', 'date');
  const reversal = ctx.id();
  const { Amount, InputVat, Cost, Paid, SourceKey, Shift, EnteredBy, Approval, ApprovedBy, ClerkDay, ClerkTurn, StockMove, ...kept } = data;
  const step = create('projectCost', reversal, {
    ...kept, ...await new Times(store).next(data.TimeKey), ...await placeOfClerk(store, ClerkDay), StockMove: await putBack(store, data),
    Shift: await drawerFor(store, ctx, { means: data.PaidFrom, date, of: data }), ...dated(date), Qty: dec(data.Qty).neg().toNumber(), Reverses: id,
    Description: `Reversal of ${data.Description}: ${reason}`,
  });
  return command(ctx, input, [step], { id: reversal });
}

/**
 * { costs, supplier }: names who is owed for costs on account that were posted before a supplier was asked for. It is done once: to change it, take the
 * cost back and post it again.
 */
export async function nameSupplier(store, input, ctx) {
  const supplier = await find(store, 'supplier', input.supplier, 'Choose the supplier who is paid later.', 'supplier');
  const ids = [...new Set(input.costs ?? [])];
  if (ids.length === 0) fail('Choose the cost.', 'costs');
  const paid = new Set((await supplierBills(store)).rows.filter((bill) => !bill.Supplier && bill.paid.cmp(ZERO) > 0).map((bill) => bill.id));
  const steps = [];
  for (const id of ids) {
    const { data } = await find(store, 'projectCost', id, 'Choose the cost.', 'costs');
    if (data.PaidFrom !== 'Payable' || data.Reverses) fail(`${data.Description} is not on account, so nobody is owed for it.`, 'costs');
    if (data.Supplier || (await store.list('costSupplier', { where: { Cost: id } })).length > 0) fail(`${data.Description} already names its supplier.`, 'costs');
    if (paid.has(id)) fail(`${data.Description} was already paid, or a part of it, with a voucher. Pay what is left with a voucher too.`, 'costs');
    steps.push(create('costSupplier', ctx.id(), { Cost: id, Supplier: supplier.id, DueDate: dueOn(data.BusinessDate, supplier) }));
  }
  return command(ctx, input, steps, { supplier: supplier.id, count: steps.length }, 'One step names about ninety costs. Name the first ones, then the rest.');
}
