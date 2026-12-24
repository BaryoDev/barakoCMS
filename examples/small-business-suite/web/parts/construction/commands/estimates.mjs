// Estimates, their versions as quotations, and variation orders: the same bill of quantities under one of two kinds.
import { isDay } from '../../../shell/dates.mjs';
import { entriesOf, positionOf } from '../position.mjs';
import {
  ZERO, amount, command, create, dated, fail, find, findProject, moneyFrom, needText, numberFrom, openDate, rateFrom, stateText, textOf, transition, vatRateOn,
} from './common.mjs';

const RATES = [['overheadRate', 'OverheadRate', 'Indirect cost'], ['contingencyRate', 'ContingencyRate', 'Contingency'], ['profitRate', 'ProfitRate', 'Profit'], ['vatRate', 'VatRate', 'VAT']];
const TOO_MANY = 'One step takes about ninety work items. Save the first ones, then add the rest.';

const ratesOf = (data) => ({ ...Object.fromEntries(RATES.map(([, name]) => [name, data[name]])), Stacked: Boolean(data.Stacked) });

function typedRates(input, defaults) {
  const rates = RATES.map(([key, name, label]) => [name, input[key] === undefined ? defaults[name] ?? 0 : rateFrom(input[key], key, label)]);
  return { ...Object.fromEntries(rates), Stacked: Boolean(input.stacked ?? defaults.Stacked) };
}

/**
 * { project, kind: 'Contract' or 'Variation', title, date, validUntil, terms, overheadRate, contingencyRate, profitRate, vatRate, stacked,
 *   items: [{ itemNo, division, description, unit, qty, unitCost or material, labour, equipment, subcontract, ofItem }] }
 */
export async function createEstimate(store, input, ctx) {
  const project = await findProject(store, input.project);
  const kind = input.kind ?? 'Contract';
  if (kind === 'Contract' && project.state !== 'Bidding') fail(`${stateText(project)}. Changes to the contract are variation orders.`, 'project');
  if (kind === 'Variation' && project.state !== 'Ongoing') fail(`${stateText(project)}. A variation order needs an ongoing project.`, 'project');
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date) || (input.validUntil && !isDay(input.validUntil))) fail('Choose the date.', 'date');
  const rates = typedRates(input, kind === 'Variation' ? await contractRates(store, project) : { VatRate: await vatRateOn(store, date) });
  if (kind === 'Variation' && rates.VatRate !== project.data.VatRate) fail('A variation order uses the VAT rate of the contract.', 'vatRate');
  const versions = await store.list('estimate', { where: { Project: project.id, Kind: kind } });
  const version = Math.max(0, ...versions.map(({ data }) => data.Version)) + 1;
  const id = ctx.id();
  const header = create('estimate', id, {
    Key: id, Project: project.id, Kind: kind, Version: version, Title: textOf(input.title) || (kind === 'Contract' ? `Quotation, version ${version}` : `Variation order ${version}`),
    EstimateDate: date, ValidUntil: input.validUntil, Terms: input.terms, ContractOf: kind === 'Contract' ? project.id : undefined, ...rates,
  });
  const items = await itemSteps(store, { estimate: id, project: project.id, kind, rates, from: 0 }, input.items ?? [], ctx);
  return command(ctx, input, [header, ...items], { id, version, total: totalOf(store, items.map((step) => step.data)), items: items.map((step) => step.id) }, TOO_MANY);
}

/** A variation order is priced like the contract unless other percentages are given. */
async function contractRates(store, project) {
  const [contract] = await store.list('estimate', { where: { Project: project.id, Kind: 'Contract' }, state: 'Accepted' });
  return contract ? ratesOf(contract.data) : { VatRate: project.data.VatRate };
}

const totalOf = (store, items) => items.reduce((sum, data) => sum.add(amount(store.preview('estimateItem', data).Amount)), ZERO).toNumber();

async function itemSteps(store, { estimate, project, kind, rates, from }, items, ctx) {
  const steps = [];
  for (const [index, item] of items.entries()) {
    const description = needText(item.description, 'Describe every work item.', 'items');
    const qty = numberFrom(item.qty, 'items', `The quantity of ${description}`) ?? ZERO;
    if (qty.isZero()) fail(`Write the quantity of ${description}.`, 'items');
    if (qty.cmp(ZERO) < 0 && kind !== 'Variation') fail(`The quantity of ${description} cannot be below zero.`, 'items');
    steps.push(create('estimateItem', ctx.id(), {
      Estimate: estimate, Project: project, ItemNo: textOf(item.itemNo) || String(from + index + 1), Sort: from + index + 1,
      Division: needText(item.division, `Choose the division of ${description}.`, 'items'), Description: description, Unit: needText(item.unit, `Write the unit of ${description}.`, 'items'),
      Qty: qty.toNumber(), OfItem: item.ofItem, ...(await unitCosts(store, item, description)), ...rates,
    }));
  }
  return steps;
}

async function unitCosts(store, item, description) {
  const UnitSubcontract = moneyFrom(item.subcontract, 'items', `The subcontract cost of ${description}`).toNumber();
  if (item.unitCost) {
    const { id, data } = await find(store, 'unitCost', item.unitCost, `Choose the build-up of ${description}.`, 'items');
    return { UnitCost: id, UnitMaterial: data.MaterialCost, UnitLabour: data.LabourCost, UnitEquipment: data.EquipmentCost, UnitSubcontract };
  }
  const [material, labour, equipment] = ['material', 'labour', 'equipment'].map((name) => moneyFrom(item[name], 'items', `The ${name} cost of ${description}`).toNumber());
  if (material + labour + equipment + UnitSubcontract === 0) fail(`${description} has no cost.`, 'items');
  return { UnitMaterial: material, UnitLabour: labour, UnitEquipment: equipment, UnitSubcontract };
}

async function draftOf(store, id) {
  const estimate = await find(store, 'estimate', id, 'Choose an estimate.', 'estimate');
  if (estimate.state !== 'Draft') fail('This estimate was already sent. Make a new version.', 'estimate');
  return estimate;
}

const listedItems = async (store, estimate) => (await store.list('estimateItem', { where: { Estimate: estimate }, state: 'Listed' })).sort((a, b) => (a.data.Sort ?? 0) - (b.data.Sort ?? 0));

/** { estimate, items } */
export async function addItems(store, input, ctx) {
  const { id, data } = await draftOf(store, input.estimate);
  const held = await store.list('estimateItem', { where: { Estimate: id } });
  const from = Math.max(0, ...held.map((item) => item.data.Sort ?? 0));
  const steps = await itemSteps(store, { estimate: id, project: data.Project, kind: data.Kind, rates: ratesOf(data), from }, input.items ?? [], ctx);
  if (steps.length === 0) fail('Add at least one work item.', 'items');
  return command(ctx, input, steps, { id, items: steps.map((step) => step.id) }, TOO_MANY);
}

/** { item } */
export async function removeItem(store, input, ctx) {
  const item = await find(store, 'estimateItem', input.item, 'Choose a work item.', 'item');
  await draftOf(store, item.data.Estimate);
  return command(ctx, input, [transition(item.id, 'Remove')], { id: item.id });
}

/** { estimate, refreshCosts, and anything createEstimate takes }: a new version with the same items unless others are given. */
export async function reviseEstimate(store, input, ctx) {
  const old = await find(store, 'estimate', input.estimate, 'Choose the estimate to revise.', 'estimate');
  const current = input.refreshCosts ? new Map((await store.list('unitCost', { state: 'Current' })).map((entry) => [entry.data.Code, entry.id])) : new Map();
  const items = input.items ?? await Promise.all((await listedItems(store, old.id)).map(({ data }) => copied(store, data, current)));
  const { data } = old;
  const kept = Object.fromEntries(RATES.map(([key, name]) => [key, data[name]]));
  return createEstimate(store, { title: undefined, terms: data.Terms, validUntil: data.ValidUntil, stacked: data.Stacked, ...kept, ...input, project: data.Project, kind: data.Kind, items }, ctx);
}

async function copied(store, data, current) {
  const code = data.UnitCost && current.size > 0 ? (await store.get(data.UnitCost)).data.Code : null;
  return {
    itemNo: data.ItemNo, division: data.Division, description: data.Description, unit: data.Unit, qty: data.Qty, ofItem: data.OfItem, subcontract: data.UnitSubcontract,
    ...(data.UnitCost ? { unitCost: current.get(code) ?? data.UnitCost } : { material: data.UnitMaterial, labour: data.UnitLabour, equipment: data.UnitEquipment }),
  };
}

/** { estimate }: the items are fixed from here on. An older version of the quotation still out is set aside. */
export async function sendEstimate(store, input, ctx) {
  const { id, data } = await draftOf(store, input.estimate);
  const items = await listedItems(store, id);
  if (items.length === 0) fail('Add at least one work item first.', 'estimate');
  const total = items.reduce((sum, item) => sum.add(amount(item.data.Amount)), ZERO).toNumber();
  const older = data.Kind === 'Contract' ? await store.list('estimate', { where: { Project: data.Project, Kind: 'Contract' }, state: 'Sent' }) : [];
  return command(ctx, input, [...older.map((entry) => transition(entry.id, 'Supersede')), transition(id, 'Send', { Total: total })], { id, total });
}

const sentOnly = (estimate) => estimate.state === 'Sent' || fail('Send this estimate to the client first.', 'estimate');

/**
 * { estimate, date, retentionRate, advanceRate, recoveryRate, startDate, targetDate }
 * Accepting a quotation signs the contract. Accepting a variation order changes the contract amount.
 */
export async function acceptEstimate(store, input, ctx) {
  const estimate = await find(store, 'estimate', input.estimate, 'Choose an estimate.', 'estimate');
  sentOnly(estimate);
  const { Kind, Total, Title, VatRate } = estimate.data;
  const project = await findProject(store, estimate.data.Project);
  const date = await openDate(store, input, ctx);
  const entries = await entriesOf(store, project.id);
  const steps = [transition(estimate.id, 'Accept', { DecidedOn: date })];
  if (Kind === 'Contract') steps.push(transition(project.id, 'Award', { ContractDate: date, VatRate, ...termsOf(input) }));
  else {
    if (project.state !== 'Ongoing') fail(`${stateText(project)}. A variation order needs an ongoing project.`, 'estimate');
    const { contract, billed } = positionOf(entries);
    if (contract.add(amount(Total)).cmp(billed) < 0) fail(`This would bring the contract below the ${billed.toFixed(2)} already billed.`, 'estimate');
  }
  const id = ctx.id();
  steps.push(create('projectEntry', id, { Project: project.id, Seq: entries.length + 1, Kind, ...dated(date), Description: Title, Estimate: estimate.id, ContractChange: Total }));
  return command(ctx, input, steps, { id: estimate.id, entry: id, project: project.id, amount: Total, date });
}

function termsOf(input) {
  for (const field of ['startDate', 'targetDate']) if (input[field] && !isDay(input[field])) fail('Choose the date.', field);
  const advanceRate = rateFrom(input.advanceRate, 'advanceRate', 'The advance payment');
  return {
    RetentionRate: rateFrom(input.retentionRate ?? 0.1, 'retentionRate', 'The retention'), AdvanceRate: advanceRate,
    RecoveryRate: rateFrom(input.recoveryRate ?? advanceRate, 'recoveryRate', 'The advance recovery'), StartDate: input.startDate, TargetDate: input.targetDate,
  };
}

/** { estimate, reason } */
export async function declineEstimate(store, input, ctx) {
  const estimate = await find(store, 'estimate', input.estimate, 'Choose an estimate.', 'estimate');
  sentOnly(estimate);
  return command(ctx, input, [transition(estimate.id, 'Decline', { EndReason: needText(input.reason, 'Write the reason.', 'reason') })], { id: estimate.id });
}

/** { estimate }: sets a draft aside. */
export async function dropEstimate(store, input, ctx) {
  const { id } = await draftOf(store, input.estimate);
  return command(ctx, input, [transition(id, 'Drop')], { id });
}
