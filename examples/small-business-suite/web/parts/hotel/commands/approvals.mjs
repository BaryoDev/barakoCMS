// Who may take money off a bill, and the note every such change leaves in the activity log, saved together with the change itself.
import { approvalFor, mayGive } from '../../shared/approval.mjs';
import { create, dec, mayApprove, nowText, peso } from './common.mjs';
import { staffOf } from './rooms.mjs';

/** Who approves, and approve() for the entry the store asks for: see web/parts/shared/APPROVAL.md. */
export const approval = approvalFor;

/** The staff id of whoever is signed in when they may approve themselves, for a command that only needs the name. */
export async function ownApproval(store, ctx) {
  const staff = mayApprove(store, ctx) ? await staffOf(store, ctx) : null;
  return staff && mayGive(staff) ? staff.id : undefined;
}

const APPROVED = 'Approved by ';

export function note(ctx, { action, subject, id, detail, reason }, { staff, approver, approval: given }) {
  return create('auditNote', ctx.id(), {
    At: nowText(ctx), Staff: staff?.id, Action: action, Subject: subject, SubjectId: id, Detail: detail, Reason: String(reason ?? '').trim() || null, ApprovedBy: approver?.id, Approval: given?.id,
  });
}

/** For notes that hold who approved as a last line of text. */
export const approverIn = (detail) => String(detail ?? '').split('\n').find((part) => part.startsWith(APPROVED))?.slice(APPROVED.length) ?? '';
export const withoutApprover = (detail) => String(detail ?? '').split('\n').filter((part) => !part.startsWith(APPROVED)).join('. ');

/** What the guest pays more or less, as the end of a note. */
export const changeText = (change) => (dec(change).isZero() ? '' : `. ${peso(dec(change).abs())} ${dec(change).cmp(0) > 0 ? 'more' : 'less'}`);

export const billOf = (booking) => ({ subject: ['Bill', booking.Number, booking.GuestName].filter(Boolean).join(' '), id: booking.id });

/** The approver of a discount agreed by hand can stand on the discount itself, where the form has it. */
export function manualIn(input, given) {
  const manual = (Array.isArray(given) ? given : [given]).find((d) => d?.kind === 'Manual');
  return manual ? { approvedBy: input.approvedBy || manual.approvedBy } : null;
}

/** A price typed below the one in the price list. */
export async function lowerPrice(store, input, ctx, { typed, listed, what, booking, reason }) {
  if (!typed || !listed || typed.cmp(listed) >= 0) return [];
  const who = await approval(store, input, ctx, 'A price below the price list');
  return [note(ctx, { action: 'Price lowered', ...billOf(booking), detail: `${what}: ${peso(typed)} in place of ${peso(listed)}`, reason }, who)];
}
