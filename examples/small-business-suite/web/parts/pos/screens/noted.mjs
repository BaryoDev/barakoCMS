// The till commands with a line in the activity log, saved together with the change. input.log is { action, subject, id, detail, reason }
// or a list of them; without an id the note is about what the command made. `approved` is the action of an approval the command asked for, and
// `approvedBy` is who agreed to something that needs no approval of its own: it gets one here, so that a name in the log is never only typed.
import { STEP_LIMIT, command, create, fail, isBlank, transition } from '../../inventory/commands/common.mjs';
import { note } from '../../hotel/commands/approvals.mjs';
import { approvalFor, isApproval } from '../../shared/approval.mjs';
import { addLayawayDeposit, cancelLayaway, closeShift, collect, dropTicket, parkTicket, releaseLayaway, returnGoods, sell, startLayaway, voidSale } from '../commands.mjs';
import { idsUntil } from '../commands/sell.mjs';
import { quick } from './catalog.mjs';

const mayLog = (store) => Boolean(store.definition('auditNote')) && store.can('create', 'auditNote');

async function agreement(store, made, { approved, approvedBy, subject, reason }, id, ctx) {
  if (approved) {
    const step = made.steps.find((one) => isApproval(one) && one.data.Action === approved);
    return { steps: [], given: step ? { id: step.id, by: step.data.ApprovedBy } : made.result?.approval ?? null };
  }
  if (!approvedBy) return { steps: [], given: null };
  const { approve } = await approvalFor(store, { approvedBy }, ctx, 'This');
  const step = approve({ action: 'Cancel', subject: id ?? subject, reason });
  return { steps: [step], given: { id: step.id, by: step.data.ApprovedBy } };
}

/** Notes that need nobody's approval, one for each action in place of many, for a sale so long that they would not fit beside it. Each detail names its goods. */
function joined(about) {
  const plain = about.filter((one) => !one.approved && !one.approvedBy);
  const groups = [...new Set(plain.map((one) => one.action))].map((action) => {
    const all = plain.filter((one) => one.action === action);
    return all.length === 1 ? all[0] : { ...all[0], subject: `${all.length} items`, detail: all.map((one) => one.detail).join('; ') };
  });
  return [...about.filter((one) => !plain.includes(one)), ...groups];
}
/** A note is one step, and one more where its approval is made with it. */
const stepsOf = (about) => about.length + about.filter((one) => one.approvedBy).length;

const noted = (make) => async (store, { log, by, ...input }, ctx) => {
  const made = await make(store, input, ctx);
  const all = [log].flat().filter(Boolean);
  if (all.length === 0 || !mayLog(store)) return made;
  const about = made.steps.length + stepsOf(all) > STEP_LIMIT ? joined(all) : all;
  if (made.steps.length + stepsOf(about) > STEP_LIMIT) fail('This is too much for one step. Do it in smaller parts.');
  const notes = [];
  for (const one of about) {
    const id = one.id ?? made.result?.id;
    const { steps, given } = await agreement(store, made, one, id, ctx);
    notes.push(...steps, note(ctx, { ...one, id }, { staff: by && { id: by }, approver: given && { id: given.by }, approval: given }));
  }
  return { ...made, steps: [...made.steps, ...notes] };
};

const idsOf = async (store, ticket) => idsUntil({ ...(await store.get(ticket)).data, id: ticket });

/** A held entry keeps the customer and the delivery it was held for, so a sale that no longer has them is saved as a new sale and the held entry is dropped with it. */
export const sellNoted = noted(async (store, { asNew, ticket, ...input }, ctx) => {
  if (!asNew) return sell(quick(store), { ...input, ticket }, ctx);
  const made = await sell(quick(store), { ...input, was: await idsOf(store, ticket), approval: undefined }, ctx);
  return { ...made, steps: [transition(ticket, 'Cancel', { EndReason: 'Finished as a new sale.' }), ...made.steps] };
});
/** A held sale that becomes a layaway is dropped with it. Its approval was for the held entry, so the layaway has its own. */
export const layawayNoted = noted(async (store, { ticket, ...input }, ctx) => {
  if (!ticket) return startLayaway(quick(store), input, ctx);
  const lines = input.lines.map(({ keptPrice, ...line }) => line);
  const made = await startLayaway(quick(store), { ...input, was: await idsOf(store, ticket), lines, approval: undefined, id: undefined }, ctx);
  return { ...made, steps: [transition(ticket, 'Cancel', { EndReason: 'Put aside as a layaway.' }), ...made.steps] };
});
export const depositNoted = noted(addLayawayDeposit);
export const releaseNoted = noted(releaseLayaway);
export const cancelLayawayNoted = noted(cancelLayaway);
export const parkNoted = noted((store, input, ctx) => parkTicket(quick(store), input, ctx));
export const dropNoted = noted(dropTicket);
export const voidNoted = noted(voidSale);
export const returnNoted = noted(returnGoods);
export const collectNoted = noted(collect);
export const closeNoted = noted(closeShift);
/** A sale given up before it was paid leaves nothing but this line. */
export const justNote = noted(async (store, input, ctx) => command(ctx, [], {}));

const filled = (data) => Object.fromEntries(Object.entries(data).filter(([, value]) => !isBlank(value)));
const NAMES = ['LastName', 'FirstName', 'Company', 'Phone', 'Address', 'CreditLimit'];
export async function addCustomer(store, input, ctx) {
  if (isBlank(input.LastName)) fail('Type at least the last name.', 'LastName');
  const id = ctx.id();
  return command(ctx, [create('customer', id, filled(Object.fromEntries(NAMES.map((name) => [name, input[name]]))))], { id });
}
