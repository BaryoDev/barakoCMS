// Unit cost build-ups and workers. A build-up is never changed: a new revision takes its place.
import { isDay } from '../../../shell/dates.mjs';
import { buildUp } from '../costing.mjs';
import { amountAboveZero, command, create, dec, fail, find, needText, numberFrom, rateFrom, textOf, transition } from './common.mjs';

function resourceLine(line, field) {
  const name = needText(line.name, 'Write the name of every material, worker and equipment.', field);
  const [qty, waste, rate] = [['qty', 'quantity'], ['waste', 'waste'], ['rate', 'rate']].map(([key, label]) => numberFrom(line[key], field, `The ${label} of ${name}`) ?? dec(0));
  if ([qty, waste, rate].some((value) => value.cmp(dec(0)) < 0)) fail(`${name}: quantity, waste and rate cannot be below zero.`, field);
  return {
    Name: name, Unit: needText(line.unit, `Write the unit of ${name}.`, field), Qty: qty.toNumber(), Rate: rate.toNumber(),
    ...(waste.isZero() ? {} : { Waste: waste.toNumber() }), ...(line.item ? { Item: line.item } : {}),
  };
}

/** { code, name, division, unit, output, minorTools, materials, labour, equipment: [{ name, unit, qty, waste, rate, item }], date, note } */
export async function saveUnitCost(store, input, ctx) {
  const code = needText(input.code, 'Write a code.', 'code');
  const lines = Object.fromEntries(['materials', 'labour', 'equipment'].map((field) => [field, (input[field] ?? []).map((line) => resourceLine(line, field))]));
  if (Object.values(lines).every((list) => list.length === 0)) fail('Add at least one material, worker or equipment.', 'materials');
  const priced = buildUp({
    Output: numberFrom(input.output, 'output', 'The output') ?? 1, MinorTools: rateFrom(input.minorTools, 'minorTools', 'Minor tools'),
    Materials: lines.materials, Labour: lines.labour, Equipment: lines.equipment,
  });
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date)) fail('Choose the date.', 'date');
  const revisions = await store.list('unitCost', { where: { Code: code } });
  const revision = Math.max(0, ...revisions.map(({ data }) => data.Revision)) + 1;
  const current = revisions.find((entry) => entry.state === 'Current');
  const id = ctx.id();
  const steps = [...(current ? [transition(current.id, 'Supersede')] : []), create('unitCost', id, {
    Code: code, Revision: revision, Name: needText(input.name, 'Write a name.', 'name'), Division: input.division, Unit: needText(input.unit, 'Write the unit.', 'unit'),
    EffectiveDate: date, Note: input.note, ...priced,
  })];
  return command(ctx, input, steps, { id, revision, directCost: store.preview('unitCost', priced).DirectCost });
}

/** { name, trade, dayRate, from } */
export async function addWorker(store, input, ctx) {
  const id = ctx.id();
  const steps = [create('worker', id, { Name: needText(input.name, 'Write the name.', 'name'), Trade: textOf(input.trade) }), rateStep(id, input, ctx)];
  return command(ctx, input, steps, { id });
}

/** { worker, dayRate, from }: earlier days keep the rate they had. */
export async function setDayRate(store, input, ctx) {
  const worker = await find(store, 'worker', input.worker, 'Choose a worker.', 'worker');
  const step = rateStep(worker.id, input, ctx);
  const held = await store.list('workerRate', { where: { Worker: worker.id, EffectiveFrom: step.data.EffectiveFrom } });
  if (held.length > 0) fail(`${worker.data.Name} already has a rate from ${step.data.EffectiveFrom}. Choose another date.`, 'from');
  return command(ctx, input, [step], { id: worker.id });
}

function rateStep(worker, input, ctx) {
  const from = input.from ?? ctx.businessDate;
  if (!isDay(from)) fail('Choose the date the rate starts.', 'from');
  return create('workerRate', ctx.id(), { Worker: worker, EffectiveFrom: from, DayRate: amountAboveZero(input.dayRate, 'dayRate', 'The day rate').toNumber() });
}
