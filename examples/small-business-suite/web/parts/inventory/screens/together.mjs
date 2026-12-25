// Two things a person does with one button, saved together or not at all.
import { STEP_LIMIT, fail, transition } from '../commands/common.mjs';
import { adjustStock, createOrder, postCount } from '../commands.mjs';
import { note } from '../../hotel/commands/approvals.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { reasonText } from './common.mjs';

/** The staff entry the server takes as the name of who approves: the one that this sign-in is linked to. */
export const approver = (me, ctx) => (me?.UserId === ctx.user?.id ? me?.id : undefined);

/** An order in the name of the person signed in. With `approve` it is approved at once, also when that person is not on the staff list. */
export async function placeOrder(store, { approve, ...input }, ctx) {
  const me = await staffOf(store, ctx);
  const own = approver(me, ctx);
  const made = await createOrder(store, { ...input, orderedBy: me?.id, approvedBy: approve ? own : undefined }, ctx);
  return approve && !own ? { ...made, steps: [...made.steps, transition(made.result.id, 'Approve', {})] } : made;
}

// Counts and adjustments change stock without a paper from outside, so each leaves a line in the activity log.
async function withNote(store, made, ctx, about) {
  if (!store.can('create', 'auditNote')) return made;
  if (made.steps.length >= STEP_LIMIT) fail('This is too many items for one step. Save them in smaller groups.');
  return { ...made, steps: [...made.steps, note(ctx, about, { staff: await staffOf(store, ctx) })] };
}

export async function adjustWithNote(store, input, ctx) {
  const made = await adjustStock(store, { ...input, staff: input.staff ?? (await staffOf(store, ctx))?.id }, ctx);
  const moves = made.steps.filter((step) => step.contentType === 'stockMove');
  return withNote(store, { ...made, result: { ...made.result, changed: moves.length } }, ctx, {
    action: 'Stock adjusted', subject: `${moves.length} ${moves.length === 1 ? 'item' : 'items'}`, id: moves[0].id, detail: [reasonText(input.reason), input.note?.trim()].filter(Boolean).join(': '),
  });
}

/** `why` explains the differences. A long count takes several goes, and the note goes with the last one. */
export async function postCountWithNote(store, input, ctx) {
  const made = await postCount(store, input, ctx);
  if (made.result.left > 0) return made;
  return withNote(store, made, ctx, { action: 'Count posted', subject: `Count ${input.number}`, id: input.count, detail: input.why });
}
