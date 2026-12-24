// Approval at the till. How it is asked for and given is shared by all parts, in web/parts/shared/approval-dialog.mjs.
import { approve, withApproval } from '../../shared/approval-dialog.mjs';
import { approveCut } from '../commands.mjs';
import { quick } from './catalog.mjs';
import { toInput } from './ticket.mjs';

export { ApprovalFields, ApproveDialog, actAs, approve, noApproval, useAsking, withApproval } from '../../shared/approval-dialog.mjs';
export { isManager } from '../../hotel/screens/common.mjs';

/**
 * What somebody agreed to on the ticket, to be added to it. An owner or supervisor who is signed in gives the approval together with the sale. Anyone
 * else's is saved at once, for the number this sale will have and what is taken off now, as the password is gone with the dialog.
 */
export async function agreeOn(ticket, typed, { store, ctx, staff }) {
  const who = await approve(typed, { store, ctx, staff });
  if (who.as === null) return { approval: '', approved: '' };
  const sale = ticket.ticket || ticket.sale || ctx.id();
  const { result } = await withApproval(approveCut, who.as)(quick(store), { ...toInput(ticket), id: sale, approval: undefined, approvedBy: who.approvedBy }, ctx);
  return { sale, approval: result.id ?? '', approved: String(result.amount) };
}
