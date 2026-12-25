// Approval at the till. How it is asked for and given is shared by all parts, in web/parts/shared/approval-dialog.mjs.
import { html, Dialog, Form, Stack, TextInput, useForm, useState } from '../../../shell/kit.mjs';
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

function ReasonDialog({ title, body, submitLabel, onYes, onClose }) {
  const form = useForm({ initial: { reason: '' }, submit: async (v) => { await onYes({ reason: v.reason.trim(), as: null }); onClose(); } });
  return html`<${Dialog} open size="small" title=${title} onClose=${onClose}><${Form} form=${form} submitLabel=${submitLabel} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <p>${body}</p><${TextInput} label="Why?" required autoFocus hint="Your name and this reason are kept in Reports, Activity." ...${form.field('reason')} />
  <//><//><//>`;
}

/** Like useAsking, for what the owner lets a cashier do alone: only the reason is asked. */
export function useReason() {
  const [asked, setAsked] = useState(null);
  return [asked && html`<${ReasonDialog} key=${asked.title} ...${asked} onClose=${() => setAsked(null)} />`, setAsked];
}
