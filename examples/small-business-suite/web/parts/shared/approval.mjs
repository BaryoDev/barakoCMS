// One way to approve what needs the owner or a supervisor. The contract, with the rule each content type needs, is in APPROVAL.md.
//
// A command makes the approval as one of its own steps and names it on the entry that needs it. Who sends that step decides: an owner or supervisor who is
// signed in sends it with the rest, and for anyone else withApproval sends it first, under the sign-in of the person who agreed.
import { create, fail, getOne, isBlank, stored, today } from '../hotel/commands/common.mjs';
import { staffOf } from '../hotel/commands/rooms.mjs';

const GIVERS = ['owner', 'supervisor'];
export const mayGive = (staff) => GIVERS.includes(String(staff?.Position ?? '').trim().toLowerCase());

/**
 * Finds who approves: the staff id in input.approvedBy, or whoever is signed in. `what` starts the sentence that refuses, such as 'A refund'.
 * Gives { staff, approver, approve }, where approve({ action, subject, amount, reason }) is the step to put in front of the entry it is for.
 */
export async function approvalFor(store, input, ctx, what) {
  const [staff, named] = await Promise.all([staffOf(store, ctx), isBlank(input.approvedBy) ? null : getOne(store, 'staff', input.approvedBy, 'Choose who approves this.', 'approvedBy')]);
  if (named && !mayGive(named)) fail(`${named.Name} cannot approve this. Ask the owner or a supervisor.`, 'approvedBy');
  if (!named && !store.can('create', 'approval')) fail(`${what} needs the approval of the owner or a supervisor.`, 'approvedBy');
  const approver = named ?? staff;
  if (!mayGive(approver)) fail(`${what} is kept with the name of who approved it. Your name must be on the staff list with the position Owner or Supervisor.`, 'approvedBy');
  if (approver.Inactive) fail(`${approver.Name} is marked as having left in the staff list, so they approve nothing. The owner can change that in Setup, Staff.`, 'approvedBy');
  const approve = ({ action, subject, amount, reason }) => create('approval', ctx.id(), {
    Action: action, Subject: subject, Amount: isBlank(amount) ? null : stored(amount), RequestedBy: staff?.id, ApprovedBy: approver.id,
    Reason: String(reason ?? '').trim() || fail('Write the reason.', 'reason'), BusinessDate: today(ctx),
  });
  return { staff, approver, approve };
}

/** Who did what a note tells. A supervisor who approves at the till sends the change and its note under their own name; the approval keeps who asked. */
export const askedBy = (note, approval) => (note.Staff === note.ApprovedBy && approval?.RequestedBy) || note.Staff;

export const isApproval = (step) => step.op === 'create' && step.contentType === 'approval';

/** Saves approvals under the sign-in of who agreed. This device then reads them, or it would refuse what names them while something still waits to be sent. */
export async function giveAs(store, as, given, ctx) {
  if (typeof as.batch === 'function') await as.batch(given, { key: ctx.id() });
  else await as.give(given);
  await Promise.all(given.map(({ id }) => store.get(id)));
}

/**
 * Wraps a command so that its approvals are given by `as`: a store signed in as the person who agreed, or null when that is whoever is signed in here.
 * Both the store and its token are only in memory, and are dropped with the dialog that asked for the password.
 */
export const withApproval = (command, as) => async (store, input, ctx) => {
  const made = await command(store, input, ctx);
  const given = made.steps.filter(isApproval);
  if (!as || given.length === 0) return made;
  await giveAs(store, as, given, ctx);
  return { ...made, steps: made.steps.filter((step) => !isApproval(step)) };
};
