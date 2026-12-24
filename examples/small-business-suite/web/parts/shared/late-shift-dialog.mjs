// A day that was worked without internet and sent too late: the owner or a supervisor agrees to its date, on the device that kept it.
import { html, Dialog, Form, Loading, Stack, TextInput, showDate, toasts, useForm, useLoad } from '../../shell/kit.mjs';
import { ApprovalFields, approve, noApproval } from './approval-dialog.mjs';
import { approveLateShift } from './late-shift.mjs';

/** What a form needs for it: its first values, its fields, and agree(values, day), which gives a function from the id of the shift to its approval. */
export const lateValues = noApproval;
export const useStaff = (store) => useLoad(async () => (await store.list('staff')).map((entry) => ({ id: entry.id, ...entry.data })), [store]);
export const LateFields = ({ store, ctx, staff, form }) => html`<${ApprovalFields} ...${{ store, ctx, staff, form }} />`;
export const agree = (values, day, { store, ctx, staff }) => async (shift) =>
  approveLateShift(store, { shift, day, reason: values.reason.trim(), ...await approve(values, { store, ctx, staff }) }, ctx);

/** late: { id, day } from lateShiftOf. onAgreed({ approval, steps }) sends the shift again. */
export function LateShiftDialog({ store, ctx, late, onAgreed, onClose }) {
  const staff = useStaff(store);
  const form = useForm({
    initial: { reason: '', ...lateValues },
    submit: async (values) => {
      await onAgreed(await agree(values, late.day, { store, ctx, staff: staff.value })(late.id));
      onClose();
      toasts.good(`The shift of ${showDate(late.day)} is sent with its own date`);
    },
  });
  return html`<${Dialog} open title=${`Send the shift of ${showDate(late.day)}`} onClose=${onClose}><${Loading} of=${staff}>${({ value }) => html`<${Form} form=${form} submitLabel="Approve and send" onCancel=${onClose}><${Stack}>
    <p>This shift was opened and sent more than a day apart, so the owner or a supervisor has to agree to its date. The sales and payments that wait behind it are then sent too, all with the date ${showDate(late.day)}.</p>
    <${TextInput} label="Why is it sent late?" required autoFocus ...${form.field('reason')} />
    <${LateFields} ...${{ store, ctx, staff: value, form }} />
  <//><//>`}<//><//>`;
}
