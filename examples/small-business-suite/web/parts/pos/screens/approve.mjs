// Approval at the till: the owner or a supervisor is signed in, or types a name and password in the box where it is needed. Both people are then on record.
import { html, Columns, Dialog, Form, Select, Stack, TextInput, dec, useForm, useState } from '../../../shell/kit.mjs';
import { demoUsers, serverOf } from '../../../shell/connect.mjs';
import { accountName } from '../../../shell/connect-server.mjs';
import { ApiStore } from '../../../engine/api-store.mjs';
import { packageDocument } from '../../../package/suite.mjs';
import { fail } from '../../inventory/commands/common.mjs';
import { approversIn } from '../../hotel/screens/approver.mjs';
import { isManager } from '../../hotel/screens/common.mjs';
import { isPractice, staffOf } from './common.mjs';

export { isManager };
const APPROVERS = ['owner', 'supervisor', 'admin', 'superadmin'];
const mayApprove = (user) => (user?.roles ?? []).some((role) => APPROVERS.includes(String(role).toLowerCase()));
export const noApproval = { approver: '', password: '' };

/** second: another person is needed even when a supervisor is signed in, because they made the entry themselves. */
export function ApprovalFields({ store, ctx, staff, form, second = false }) {
  if (isManager(ctx) && !second) return html`<p class="hint">Your name, ${ctx.user.name}, is kept with this.</p>`;
  if (isPractice(store)) {
    const people = approversIn(staff).filter((p) => !second || p.Name !== ctx.user.name);
    return html`<${Select} label="Approved by" required placeholder="Choose who agreed" options=${people.map((p) => ({ value: p.id, label: p.Name }))} ...${form.field('approver')}
      hint=${people.length ? 'In your own business this person types a name and password here. The practice copy only asks who.' : 'Nobody else in the staff list has the position Owner or Supervisor.'} />`;
  }
  return html`<${Stack} tight><${Columns} min=${190}>
      <${TextInput} label="Supervisor's sign-in name" required autoComplete="off" ...${form.field('approver')} />
      <${TextInput} label="Supervisor's password" type="password" required autoComplete="off" ...${form.field('password')} />
    <//><p class="hint">You stay signed in. Both names are kept with this.</p><//>`;
}

async function askServer({ approver, password }, ctx) {
  const config = await fetch('./config.json').then((answer) => answer.json(), () => fail('The password cannot be checked without internet. Try again when it is back.', 'password'));
  const tenant = ctx.tenant.id === 'main' ? config.tenant ?? null : ctx.tenant.id;
  const own = new ApiStore({ baseUrl: serverOf(config), packageDocument, tenant });
  try {
    await own.login(accountName(approver, config.staffDomain), password);
  } catch (error) {
    if (error.offline || error.status === 0) fail('The password cannot be checked without internet. Try again when it is back.', 'password');
    if ([400, 401, 403].includes(error.status)) fail('That name and password do not match.', 'password');
    throw error;
  }
  if (!own.user) fail('This account asks for a second step to sign in, so it cannot approve here.', 'approver');
  return own;
}

/** Gives { approvedBy, name, as }: the staff entry that goes on record, and the store that acts for that person. */
export async function approve({ approver, password } = {}, { store, ctx, staff, second = false }) {
  if (isManager(ctx) && !second) {
    const me = staffOf(staff, ctx.user) ?? fail('Your own name is not in the staff list. Add it in Setup, Staff.');
    return { approvedBy: me.id, name: me.Name, as: null };
  }
  if (isPractice(store)) {
    const person = approversIn(staff).find((p) => p.id === approver) ?? fail('Choose who agreed.', 'approver');
    return { approvedBy: person.id, name: person.Name, as: demoUsers().find((user) => user.role.toLowerCase() === person.Position.trim().toLowerCase()) };
  }
  const own = await askServer({ approver, password }, ctx);
  if (!mayApprove(own.user)) fail(`${own.user.name} is not a supervisor or the owner.`, 'approver');
  if (own.user.id === ctx.user.id) fail('Another person has to approve this.', 'approver');
  const person = staffOf(staff, own.user) ?? fail(`${own.user.name} is not in the staff list. Add the name in Setup, Staff.`, 'approver');
  return { approvedBy: person.id, name: person.Name, as: own };
}

/** Runs work(store) as the person who approved, for the steps the server lets only them do. */
export async function actAs(store, as, work) {
  if (as === null) return work(store);
  if (!isPractice(store)) return work(as);
  const before = store.user;
  store.user = { id: as.id, name: as.name, role: as.role, roles: as.roles };
  try { return await work(store); } finally { store.user = before; }
}

/** Asks why and who agreed, then does it. onYes({ reason, approvedBy, name, as }) saves. */
export function ApproveDialog({ store, ctx, staff, title, children, reasonLabel = 'Why?', submitLabel, second, onYes, onClose, size }) {
  const form = useForm({
    initial: { reason: '', ...noApproval },
    submit: async (v) => { await onYes({ reason: v.reason.trim(), ...await approve(v, { store, ctx, staff, second }) }); onClose(); },
  });
  return html`<${Dialog} open title=${title} size=${size} onClose=${onClose}><${Form} form=${form} submitLabel=${submitLabel} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    ${children}<${TextInput} label=${reasonLabel} required autoFocus ...${form.field('reason')} />
    <${ApprovalFields} ...${{ store, ctx, staff, form, second }} />
  <//><//><//>`;
}

/** useAsking() gives [box, ask]: ask({ title, body, onYes, ... }) opens an approval, and box is put on the screen. */
export function useAsking(given) {
  const [asked, setAsked] = useState(null);
  const box = asked && html`<${ApproveDialog} key=${asked.title} ...${given} ...${asked} onClose=${() => setAsked(null)}>${asked.body && html`<p>${asked.body}</p>`}<//>`;
  return [box, setAsked];
}

export const isLower = (price, first) => dec(price).cmp(dec(first)) < 0;
