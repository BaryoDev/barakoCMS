// A shift is opened for today. When a day was worked without internet and sent later, the owner or a supervisor agrees to its real date.
import { fail } from '../hotel/commands/common.mjs';
import { approvalFor, giveAs } from './approval.mjs';

/**
 * The approval for one shift of one earlier day, as { approval, steps }: its id for the shift's field Approval, and the steps to send in front of the
 * shift. `as` is the store of the person who agreed, which saves the approval at once. It is null when that person is signed in here: then the
 * approval goes with the shift, because an entry that names a shift that waits would wait behind it.
 */
export async function approveLateShift(store, { shift, day, reason, approvedBy, as }, ctx) {
  if (store.status?.online === false) fail('An approval needs the internet. Try again when it is back.');
  const { approve } = await approvalFor(store, { approvedBy }, { ...ctx, businessDate: day }, 'A shift of an earlier day');
  const step = approve({ action: 'LateShift', subject: shift, reason });
  if (!as) return { approval: step.id, steps: [step] };
  await giveAs(store, as, [step], ctx);
  return { approval: step.id, steps: [] };
}
