// Two changes of a quotation still being made, each one step for the user. The records are only added, so a change is a removal and an addition.
import { addItems, copyItems, dropEstimate, removeItem, reviseEstimate } from '../commands.mjs';

/** { item, change }: puts the changed work item in the place of the old one. */
export async function changeItem(store, { item, change }, ctx) {
  const { data } = await store.get(item);
  const removed = await removeItem(store, { item }, ctx);
  const added = await addItems(store, { estimate: data.Estimate, items: [{ itemNo: data.ItemNo, ofItem: data.OfItem, ...change }] }, ctx);
  const steps = added.steps.map((step) => ({ ...step, data: { ...step.data, Sort: data.Sort } }));
  return { ...added, steps: [...removed.steps, ...steps] };
}

/** { estimate, and what reviseEstimate takes }: every work item is priced again, so the draft is replaced by a new one. */
export async function changeRates(store, input, ctx) {
  const { data } = await store.get(input.estimate);
  const title = /version \d+$/.test(data.Title) ? undefined : data.Title;
  const dropped = await dropEstimate(store, { estimate: input.estimate }, ctx);
  const revised = await reviseEstimate(store, { title, date: data.EstimateDate, ...input }, ctx);
  return { ...revised, steps: [...dropped.steps, ...revised.steps] };
}

/** Puts in the work items a draft is still missing, one part after another. Each part is saved, so a stop in between loses nothing. */
export async function copyRest(run, estimate) {
  const saved = ({ result }) => result.left === 0 && { title: `All ${result.count} work items are in`, detail: 'Look at the price, then change what is needed.' };
  while ((await run(copyItems, { estimate }, { saved })).result.left > 0);
}

/** The steps from what the work costs the contractor to what the client pays, in words. `parts` holds the amount of each. */
export function priceSteps(parts, { overhead, contingency, profit, vat, stacked }) {
  const on = (first, later) => (stacked ? later : first);
  return [
    { label: 'Direct cost', note: 'Materials, labour, equipment and subcontractors', value: parts.direct },
    { label: 'Indirect cost', note: `Office, supervision and permits: ${overhead}% of the direct cost`, value: parts.overhead },
    { label: 'Contingency', note: `For what cannot be foreseen: ${contingency}% of the ${on('direct cost', 'direct and indirect cost')}`, value: parts.contingency },
    { label: 'Profit', note: `${profit}% of the ${on('direct cost', 'three amounts above')}`, value: parts.profit },
    vat === '0' ? null : { label: 'VAT', note: `${vat}% of all of the above`, value: parts.vat },
    parts.rounding ? { label: 'Rounding', note: 'The client pays by the unit, and the price of each unit is rounded to the centavo', value: parts.rounding } : null,
    { label: 'Price to the client', value: parts.total, strong: true },
  ];
}
