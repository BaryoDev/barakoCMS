// What is taken off a ticket without the law asking for it, and the approval that covers it. One approval covers the whole ticket, up to its amount.
import { command, dec, fail, peso, stored } from '../../inventory/commands/common.mjs';
import { approvalFor } from '../../shared/approval.mjs';
import { priceTicket } from './pricing.mjs';

const reasonIn = ({ discount, lines }) => discount?.reason || lines.find((line) => line.priceReason)?.priceReason || 'Sold for less than the price list';

/** The approval given earlier for this sale, or null when it was for another sale: its goods may have been put aside again under a new number. */
async function givenFor(store, id, sale) {
  const found = id ? await store.get(id) : null;
  return found && found.data.Action === 'Discount' && found.data.Subject === sale ? { ...found.data, id } : null;
}

/** Whether an approval can be had here and now: somebody agrees, whoever is signed in may agree, or the one given earlier covers it. */
export async function mayAgree(store, input, { sale, priced }) {
  if (input.approvedBy || store.can('create', 'approval')) return true;
  const given = await givenFor(store, input.approval, sale);
  return given !== null && priced.cut.cmp(given.Amount) <= 0;
}

/** { steps, id, by, amount, on(line) }: the steps that give the approval, and on() writes it on the lines that need it. */
export async function agreedCut(store, input, ctx, { sale, priced }) {
  if (priced.cut.isZero()) return { steps: [], on: ({ data }) => data };
  const on = (id, by) => ({ data, shown }) => (dec(shown.Reduced).isZero() ? data : { ...data, Approval: id, ApprovedBy: by });
  const given = await givenFor(store, input.approval, sale);
  if (given && priced.cut.cmp(given.Amount) <= 0) return { steps: [], id: given.id, by: given.ApprovedBy, amount: given.Amount, on: on(given.id, given.ApprovedBy) };
  if (given && !input.approvedBy && !store.can('create', 'approval')) fail(`The approval is for ${peso(given.Amount)} off, and this ticket now takes off ${peso(priced.cut)}. Ask for it again.`, 'approvedBy');
  const { approve, approver } = await approvalFor(store, input, ctx, 'A lower price or a discount');
  const step = approve({ action: 'Discount', subject: sale, amount: priced.cut, reason: reasonIn(input) });
  return { steps: [step], id: step.id, by: approver.id, amount: stored(priced.cut), on: on(step.id, approver.id) };
}

/** Gives the approval while the ticket is still being rung up: { id, lines, discount, approvedBy }, where `id` is the one the sale will have. */
export async function approveCut(store, input, ctx) {
  const priced = await priceTicket(store, input, ctx);
  const agreed = await agreedCut(store, input, ctx, { sale: input.id, priced });
  return command(ctx, agreed.steps, { id: agreed.id ?? null, amount: agreed.amount ?? 0 });
}
