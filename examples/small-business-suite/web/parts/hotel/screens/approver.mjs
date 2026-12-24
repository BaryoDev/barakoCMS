import { html, Dialog, Form, Stack, Select, TextInput, useForm } from '../../../shell/kit.mjs';
import { isManager } from './common.mjs';

const mayGive = (person) => ['owner', 'supervisor'].includes(String(person.Position ?? '').trim().toLowerCase());
export const approversIn = (staff) => (staff ?? []).filter((p) => mayGive(p) && !p.Inactive);

/** Who agreed. Nobody is asked when the owner or a supervisor is signed in, because the record then holds their own name. */
export function Approver({ ctx, staff, value, onValue, error, form, name = 'approvedBy' }) {
  if (isManager(ctx)) return null;
  const people = approversIn(staff);
  return html`<${Select} label="Approved by" name=${name} form=${form} required value=${value} onValue=${onValue} error=${error} placeholder="Choose who agreed" options=${people.map((p) => ({ value: p.id, label: p.Name }))}
    hint=${people.length ? 'Ask the owner or a supervisor first. Their name is kept in the record with yours.' : 'Nobody in the staff list has the position Owner or Supervisor. Ask the owner to correct it in Setup, Staff.'} />`;
}

/** For a preview only: somebody who may approve, so that the price shows before the real name is chosen. */
export const anyApprover = (staff) => approversIn(staff)[0]?.id ?? null;

/** Asks why, and who agreed, before something is taken off the record. onYes({ reason, approvedBy }) saves it. */
export function VoidDialog({ ctx, staff, title, body, ask, submitLabel, onYes, onClose }) {
  const form = useForm({ initial: { reason: '', approvedBy: '' }, submit: (v) => onYes({ reason: v.reason.trim(), approvedBy: v.approvedBy || null }) });
  return html`<${Dialog} open title=${title} onClose=${onClose}><${Form} form=${form} submitLabel=${submitLabel} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <p>${body}</p><${TextInput} label=${ask} required autoFocus ...${form.field('reason')} /><${Approver} ctx=${ctx} staff=${staff} ...${form.field('approvedBy')} />
  <//><//><//>`;
}
