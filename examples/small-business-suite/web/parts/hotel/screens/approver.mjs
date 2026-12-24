import { html, Columns, Dialog, Form, Stack, TextInput, useForm, useRef, useState } from '../../../shell/kit.mjs';
import { mayGive } from '../../shared/approval.mjs';
import { run as submit } from '../../../engine/run.mjs';
import { ApprovalFields, actAs, approve, mayApprove, noApproval, withApproval } from '../../shared/approval-dialog.mjs';

export { noApproval };
export const approversIn = (staff) => (staff ?? []).filter((p) => mayGive(p) && !p.Inactive);
/** For a preview only: somebody who may approve, so that the price shows before the real person has agreed. */
export const anyApprover = (staff) => approversIn(staff)[0]?.id ?? null;

const isAsked = (form, when) => Boolean(when || form.errors.approver || form.field('approver').value);

/** The box where the owner or a supervisor agrees with their own name and password. It also shows once a command says that it is needed. */
export function Approver({ store, ctx, staff, form, when = true }) {
  return isAsked(form, when) && html`<${ApprovalFields} ...${{ store, ctx, staff, form }} />`;
}

/** The same with a reason in front, for a form that has no reason of its own. */
export function AgreedBox({ form, when, reasonLabel, ...given }) {
  return isAsked(form, when) && html`<${Stack}><${Columns} min=${220}><${TextInput} label=${reasonLabel} required ...${form.field('reason')} /><//><${Approver} form=${form} when=${when} ...${given} /><//>`;
}

// run() knows a second try after a lost answer by the command itself, so each command is wrapped once and not at every save.
const wrapped = new WeakMap();
function inNameOf(command) {
  if (!wrapped.has(command)) {
    const one = { as: null, byThem: false };
    one.command = (...args) => (one.byThem ? doneBy : withApproval)(command, one.as)(...args);
    wrapped.set(command, one);
  }
  return wrapped.get(command);
}

/** For what the clerk's own role may not do at all: the person who agreed does the whole of it, and it is written in their name. */
const doneBy = (command, as) => (!as ? command : async (store, input, ctx) => {
  const { result } = await actAs(store, as, (own) => submit(own, command, input, { ...ctx, user: as.user ?? as }));
  return { steps: [], result };
});

/** Saves with the approval typed in the form. needed says whether one is asked for; typed is { approver, password }. byThem: see doneBy. */
export async function runAgreed({ store, ctx, run, staff }, command, input, typed, needed, { byThem = false, ...options } = {}) {
  const who = needed || typed.approver ? await approve(typed, { store, ctx, staff }) : { approvedBy: null, as: null };
  const one = inNameOf(command);
  Object.assign(one, { as: who.as, byThem });
  try {
    return await run(one.command, { ...input, approvedBy: who.approvedBy }, options);
  } catch (error) {
    if (error?.field === 'approvedBy') error.field = mayApprove(ctx.user) ? null : 'approver';
    throw error;
  } finally {
    one.as = null;
  }
}

/** For a form that keeps a draft on the device: the name and password typed here stay out of it. */
export function useSecret(form) {
  const [secret, setSecret] = useState(noApproval);
  const typed = useRef(secret);
  const field = (name) => (Object.hasOwn(noApproval, name)
    ? { ...form.field(name), value: secret[name], onValue: (next) => { typed.current = { ...typed.current, [name]: next }; setSecret(typed.current); } } : form.field(name));
  return { ...form, field, typed };
}

/** Asks why, and who agreed, before something is taken off the record. */
export function VoidDialog({ store, ctx, run, staff, title, body, ask, submitLabel, command, input, saved, byThem, onClose }) {
  const form = useForm({
    initial: { reason: '', ...noApproval },
    submit: async (v) => { await runAgreed({ store, ctx, run, staff }, command, { ...input, reason: v.reason.trim() }, v, true, { saved, byThem }); onClose(); },
  });
  return html`<${Dialog} open title=${title} onClose=${onClose}><${Form} form=${form} submitLabel=${submitLabel} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <p>${body}</p><${TextInput} label=${ask} required autoFocus ...${form.field('reason')} /><${Approver} ...${{ store, ctx, staff, form }} />
  <//><//><//>`;
}
