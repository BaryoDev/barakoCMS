// Estimates, their versions as quotations, and variation orders: the same bill of quantities under one of two kinds.
import { isDay } from '../../../shell/dates.mjs';
import { entriesOf, overpaidOf, positionOf } from '../position.mjs';
import { AT_ONCE, copyId, copyNote, copyNoteOf, needWhole } from './estimate-copies.mjs';
import {
  ZERO, amount, command, create, dated, fail, find, findProject, moneyFrom, needText, notAhead, numberFrom, pastDate, rateFrom, stateText, textOf, transition, vatClaimOn, vatOfContract, vatRateOn,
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
  if (kind === 'Variation') refuseAfterRelease(positionOf(await entriesOf(store, project.id)), 'project');
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date) || (input.validUntil && !isDay(input.validUntil))) fail('Choose the date.', 'date');
  notAhead(ctx, date, 'A quotation is not dated in the future.');
  const { rates, TaxSetting } = await (kind === 'Variation' ? variationRates : quotationRates)(store, input, project, date);
  const versions = await store.list('estimate', { where: { Project: project.id, Kind: kind } });
  const version = Math.max(0, ...versions.map(({ data }) => data.Version)) + 1;
  const id = ctx.id();
  const header = create('estimate', id, {
    Key: id, Project: project.id, Kind: kind, Version: version, Title: textOf(input.title) || (kind === 'Contract' ? `Quotation, version ${version}` : `Variation order ${version}`),
    EstimateDate: date, ValidUntil: input.validUntil, Terms: input.terms, ContractOf: kind === 'Contract' ? project.id : undefined, EndReason: input.copyNote, ...rates, TaxSetting,
  });
  const items = await itemSteps(store, { estimate: id, project: project.id, kind, rates, from: 0 }, input.items ?? [], ctx);
  return command(ctx, input, [header, ...items], { id, version, total: totalOf(store, items.map((step) => step.data)), items: items.map((step) => step.id) }, TOO_MANY);
}

/** Releasing the retention ends the billing, so extra work agreed after it could never be billed. */
function refuseAfterRelease({ released }, field) {
  if (!released.isZero()) fail('The retention of this project was already released, so nothing more can be billed on it. Start a new project for the extra work, or cancel the release of the retention first.', field);
}

async function quotationRates(store, input, _project, date) {
  const rates = typedRates(input, { VatRate: await vatRateOn(store, date) });
  return { rates, TaxSetting: rates.VatRate > 0 ? await vatClaimOn(store, date, 'vatRate') : undefined };
}

/** A variation order has the VAT of the contract, and none on a day the business is not registered. */
async function variationRates(store, input, project, date) {
  const { VatRate, TaxSetting } = await vatOfContract(store, project, date);
  const rates = typedRates(input, { ...await contractRates(store, project), VatRate });
  if (rates.VatRate !== VatRate) fail('A variation order uses the VAT rate of the contract.', 'vatRate');
  return { rates, TaxSetting };
}

/** A variation order is priced like the contract unless other percentages are given. */
async function contractRates(store, project) {
  const [contract] = await store.list('estimate', { where: { Project: project.id, Kind: 'Contract' }, state: 'Accepted' });
  return contract ? ratesOf(contract.data) : { VatRate: project.data.VatRate };
}

const totalOf = (store, items) => items.reduce((sum, data) => sum.add(amount(store.preview('estimateItem', data).Amount)), ZERO).toNumber();

async function itemSteps(store, { estimate, project, kind, rates, from }, items, ctx) {
  const steps = [];
  const buildUps = new Map();
  for (const [index, item] of items.entries()) {
    const description = needText(item.description, 'Describe every work item.', 'items');
    const qty = numberFrom(item.qty, 'items', `The quantity of ${description}`) ?? ZERO;
    if (qty.isZero()) fail(`Write the quantity of ${description}.`, 'items');
    if (qty.cmp(ZERO) < 0 && kind !== 'Variation') fail(`The quantity of ${description} cannot be below zero.`, 'items');
    steps.push(create('estimateItem', ctx.id(), {
      Estimate: estimate, Project: project, ItemNo: textOf(item.itemNo) || String(from + index + 1), Sort: from + index + 1,
      Division: needText(item.division, `Choose the division of ${description}.`, 'items'), Description: description, Unit: needText(item.unit, `Write the unit of ${description}.`, 'items'),
      Qty: qty.toNumber(), OfItem: item.ofItem, ...(await unitCosts(store, item, description, buildUps)), ...rates,
    }));
  }
  return steps;
}

async function unitCosts(store, item, description, buildUps) {
  const UnitSubcontract = moneyFrom(item.subcontract, 'items', `The subcontract cost of ${description}`).toNumber();
  if (item.unitCost) {
    if (!buildUps.has(item.unitCost)) buildUps.set(item.unitCost, await find(store, 'unitCost', item.unitCost, `Choose the build-up of ${description}.`, 'items'));
    const { id, data } = buildUps.get(item.unitCost);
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

/** A draft that holds everything it was copied from. Until then nothing in it changes. */
async function wholeDraftOf(store, id) {
  const estimate = await draftOf(store, id);
  await needWhole(store, estimate);
  return estimate;
}

const listedItems = async (store, estimate) => (await store.list('estimateItem', { where: { Estimate: estimate }, state: 'Listed' })).sort((a, b) => (a.data.Sort ?? 0) - (b.data.Sort ?? 0));

/** { estimate, items } */
export async function addItems(store, input, ctx) {
  const { id, data } = await wholeDraftOf(store, input.estimate);
  const held = await store.list('estimateItem', { where: { Estimate: id } });
  const from = Math.max(0, ...held.map((item) => item.data.Sort ?? 0));
  const steps = await itemSteps(store, { estimate: id, project: data.Project, kind: data.Kind, rates: ratesOf(data), from }, input.items ?? [], ctx);
  if (steps.length === 0) fail('Add at least one work item.', 'items');
  return command(ctx, input, steps, { id, items: steps.map((step) => step.id) }, TOO_MANY);
}

/** { item } */
export async function removeItem(store, input, ctx) {
  const item = await find(store, 'estimateItem', input.item, 'Choose a work item.', 'item');
  await wholeDraftOf(store, item.data.Estimate);
  return command(ctx, input, [transition(item.id, 'Remove')], { id: item.id });
}

/**
 * { estimate, refreshCosts, and anything createEstimate takes }: a new version with the same items unless others are given. Its VAT is that of its own date.
 * More items than one step takes come in with copyItems, and until the last one is in the draft cannot be given to the client: `left` says how many.
 */
export async function reviseEstimate(store, input, ctx) {
  const old = await find(store, 'estimate', input.estimate, 'Choose the estimate to revise.', 'estimate');
  const { data } = old;
  const kept = Object.fromEntries(RATES.filter(([, name]) => name !== 'VatRate').map(([key, name]) => [key, data[name]]));
  const given = { title: undefined, terms: data.Terms, validUntil: data.ValidUntil, stacked: data.Stacked, ...kept, ...input, project: data.Project, kind: data.Kind };
  if (input.items) return createEstimate(store, given, ctx);
  await needWhole(store, old);
  const all = await listedItems(store, old.id);
  const refresh = Boolean(input.refreshCosts);
  const first = all.slice(0, AT_ONCE);
  const left = all.length - first.length;
  const made = await createEstimate(store, { ...given, items: await copied(store, first, refresh), ...(left > 0 && { copyNote: copyNote({ source: old.id, count: all.length, refresh }) }) }, ctx);
  return { ...made, result: { ...made.result, left } };
}

/** { estimate }: the next work items of a draft that is still being copied. Done again after a lost answer, or by two people at once, no item comes in twice. */
export async function copyItems(store, input, ctx) {
  const { id, data } = await draftOf(store, input.estimate);
  const note = copyNoteOf(data);
  const held = new Set((await store.list('estimateItem', { where: { Estimate: id } })).map((item) => item.data.Sort));
  const source = note ? await listedItems(store, note.source) : [];
  if (note && source.length !== note.count) fail('The quotation this one is copied from was changed. Set this draft aside and make a new version.', 'estimate');
  const missing = source.map((item, index) => ({ item, sort: index + 1 })).filter(({ sort }) => !held.has(sort));
  const next = missing.slice(0, AT_ONCE);
  const items = await copied(store, next.map(({ item }) => item), note?.refresh);
  const made = await itemSteps(store, { estimate: id, project: data.Project, kind: data.Kind, rates: ratesOf(data), from: 0 }, items, ctx);
  const steps = made.map((step, index) => ({ ...step, id: copyId(id, next[index].sort), data: { ...step.data, Sort: next[index].sort } }));
  return { steps, key: steps[0]?.id ?? ctx.id(), result: { id, count: source.length, left: missing.length - next.length } };
}

/** What to write again for items already listed, at the unit costs of today when `refresh` is on. */
async function copied(store, items, refresh) {
  const buildUps = refresh ? await store.list('unitCost') : [];
  const codes = new Map(buildUps.map(({ id, data }) => [id, data.Code]));
  const current = new Map(buildUps.filter(({ state }) => state === 'Current').map(({ id, data }) => [data.Code, id]));
  return items.map(({ data }) => ({
    itemNo: data.ItemNo, division: data.Division, description: data.Description, unit: data.Unit, qty: data.Qty, ofItem: data.OfItem, subcontract: data.UnitSubcontract,
    ...(data.UnitCost ? { unitCost: current.get(codes.get(data.UnitCost)) ?? data.UnitCost } : { material: data.UnitMaterial, labour: data.UnitLabour, equipment: data.UnitEquipment }),
  }));
}

/** { estimate }: the items are fixed from here on. An older version of the quotation still out is set aside. */
export async function sendEstimate(store, input, ctx) {
  const { id, data } = await wholeDraftOf(store, input.estimate);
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
  const date = await pastDate(store, input, ctx);
  const entries = await entriesOf(store, project.id);
  const steps = [transition(estimate.id, 'Accept', { DecidedOn: date })];
  const warnings = [];
  if (Kind === 'Contract') {
    const terms = termsOf(input);
    steps.push(transition(project.id, 'Award', { ContractDate: date, VatRate, ...terms }));
    warnings.push(advanceNotice(Total, terms));
  } else {
    if (project.state !== 'Ongoing') fail(`${stateText(project)}. A variation order needs an ongoing project.`, 'estimate');
    const position = positionOf(entries);
    refuseAfterRelease(position, 'estimate');
    const { billed } = position;
    const contract = position.contract.add(amount(Total));
    if (contract.cmp(billed) < 0) fail(`This would bring the contract below the ${billed.toFixed(2)} already billed. Cancel the last billing first.`, 'estimate');
    const overpaid = overpaidOf({ ...position, contract }, project.state);
    if (!overpaid.isZero()) warnings.push(`The client was billed ${overpaid.toFixed(2)} more than the work that is left. Give it back from the page of the project.`);
  }
  const id = ctx.id();
  steps.push(create('projectEntry', id, { Project: project.id, Seq: entries.length + 1, Kind, ...dated(date), Description: Title, Estimate: estimate.id, ContractChange: Total }));
  return command(ctx, input, steps, { id: estimate.id, entry: id, project: project.id, amount: Total, date, warnings: warnings.filter(Boolean) });
}

/** Says when an advance is not taken back by the agreed share of each billing alone, and where the rest comes from. Empty when it is. */
export function advanceNotice(contract, { RetentionRate, AdvanceRate, RecoveryRate }) {
  const [whole, kept] = [amount(contract), amount(1).sub(amount(RetentionRate))];
  const advance = whole.mul(amount(AdvanceRate)).round(2);
  const byShares = whole.mul(amount(RecoveryRate).min(kept)).round(2);
  if (advance.cmp(byShares) <= 0) return '';
  const fromRetention = advance.sub(whole.mul(kept).round(2)).max(ZERO);
  return `The agreed share of each billing takes back only ${byShares.toFixed(2)} of the advance of ${advance.toFixed(2)}. The last billings take back the rest, so they pay less or nothing${fromRetention.isZero() ? '' : `, and at least ${fromRetention.toFixed(2)} comes off the retention at the end`}.`;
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
