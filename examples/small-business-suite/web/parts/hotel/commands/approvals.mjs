// Who may take money off a bill, and the note every such change leaves in the activity log, saved together with the change itself.
import { create, fail, getOne, isBlank, mayApprove, nowText, peso } from './common.mjs';
import { staffOf } from './rooms.mjs';

const mayGive = (staff) => ['owner', 'supervisor'].includes(String(staff.Position ?? '').trim().toLowerCase());

/**
 * An owner or supervisor who is signed in approves with their own name; for anyone else `approvedBy` names one from the staff list.
 * The server checks the same, by the position on the staff list. Gives { staff, approver } for the note.
 */
export async function approval(store, input, ctx, what) {
  const [staff, named] = await Promise.all([staffOf(store, ctx), isBlank(input.approvedBy) ? null : getOne(store, 'staff', input.approvedBy, 'Choose who approves this.', 'approvedBy')]);
  if (named && !mayGive(named)) fail(`${named.Name} cannot approve this. Choose the owner or a supervisor.`, 'approvedBy');
  if (named) return { staff, approver: named };
  if (!mayApprove(store, ctx)) fail(`${what} needs the approval of the owner or a supervisor.`, 'approvedBy');
  if (!staff || !mayGive(staff)) fail(`${what} is kept with the name of who approved it. Your name must be on the staff list with the position Owner or Supervisor.`, 'approvedBy');
  return { staff, approver: staff };
}

/** The staff id of whoever is signed in when they may approve themselves, for a command that only needs the name. */
export async function ownApproval(store, ctx) {
  const staff = mayApprove(store, ctx) ? await staffOf(store, ctx) : null;
  return staff && mayGive(staff) ? staff.id : undefined;
}

const APPROVED = 'Approved by ';

export function note(ctx, { action, subject, id, detail, reason }, { staff, approver }) {
  return create('auditNote', ctx.id(), {
    At: nowText(ctx), Staff: staff?.id, Action: action, Subject: subject, SubjectId: id, Detail: detail, Reason: String(reason ?? '').trim() || null, ApprovedBy: approver?.id,
  });
}

/** Writes the approver that the notes name on the new charges too, where the server looks for it. */
export function withApprover(steps) {
  const by = steps.find((s) => s.contentType === 'auditNote' && s.data.ApprovedBy)?.data.ApprovedBy;
  return by ? steps.map((s) => (s.op === 'create' && s.contentType === 'folioLine' ? { ...s, data: { ...s.data, ApprovedBy: s.data.ApprovedBy ?? by } } : s)) : steps;
}

/** For notes that hold who approved as a last line of text. */
export const approverIn = (detail) => String(detail ?? '').split('\n').find((part) => part.startsWith(APPROVED))?.slice(APPROVED.length) ?? '';
export const withoutApprover = (detail) => String(detail ?? '').split('\n').filter((part) => !part.startsWith(APPROVED)).join('. ');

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
