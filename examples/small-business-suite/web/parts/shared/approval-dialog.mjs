// Approval on a screen: the owner or a supervisor is signed in, or types a name and password in the box where it is needed. Both people are then on record.
import { html, Columns, Dialog, Form, Select, Stack, TextInput, useForm, useState } from '../../shell/kit.mjs';
import { serverOf } from '../../shell/connect.mjs';
import { accountName } from '../../shell/connect-server.mjs';
import { ApiStore } from '../../engine/api-store.mjs';
import { LocalStore } from '../../engine/local-store.mjs';
import { packageDocument } from '../../package/suite.mjs';
import { fail } from '../hotel/commands/common.mjs';
import { mayGive } from './approval.mjs';

export { withApproval } from './approval.mjs';

const OFFLINE = 'An approval needs the internet, because the server checks the password. Try again when it is back, or ask the owner or a supervisor to sign in.';
const GIVERS = ['owner', 'supervisor', 'admin', 'superadmin'];
const rolesOf = (user) => (user?.roles?.length ? user.roles : [user?.role]).filter(Boolean).map((role) => String(role).toLowerCase());
export const mayApprove = (user) => rolesOf(user).some((role) => GIVERS.includes(role));
export const noApproval = { approver: '', password: '' };

const isPractice = (store) => store instanceof LocalStore;
const isOffline = (store) => store.status?.online === false;
const staffOf = (staff, user) => staff.find((s) => s.UserId && s.UserId === user.id) ?? null;
const giversIn = (staff) => (staff ?? []).filter((p) => mayGive(p) && !p.Inactive);

/** second: another person is needed even when a supervisor is signed in, because they made the entry themselves. */
export function ApprovalFields({ store, ctx, staff, form, second = false }) {
  if (mayApprove(ctx.user) && !second) return html`<p class="hint">Your name, ${ctx.user.name}, is kept with this.</p>`;
  if (isPractice(store)) {
    const people = giversIn(staff).filter((p) => p.UserId && (!second || p.UserId !== ctx.user.id));
    return html`<${Select} label="Approved by" required placeholder="Choose who agreed" options=${people.map((p) => ({ value: p.id, label: p.Name }))} ...${form.field('approver')}
      hint=${people.length ? 'In your own business this person types a name and password here. The practice copy only asks who.' : 'Nobody else in the staff list has the position Owner or Supervisor.'} />`;
  }
  return html`<${Stack} tight>${isOffline(store) && html`<p class="hint">${OFFLINE}</p>`}<${Columns} min=${190}>
      <${TextInput} label="Supervisor's sign-in name" required autoComplete="off" ...${form.field('approver')} />
      <${TextInput} label="Supervisor's password" type="password" required autoComplete="off" ...${form.field('password')} />
    <//><p class="hint">You stay signed in. Both names are kept with this.</p><//>`;
}

async function signInAs({ approver, password }, ctx) {
  const config = await fetch('./config.json').then((answer) => answer.json(), () => fail(OFFLINE, 'password'));
  const tenant = ctx.tenant.id === 'main' ? config.tenant ?? null : ctx.tenant.id;
  const own = new ApiStore({ baseUrl: serverOf(config), packageDocument, tenant });
  try {
    await own.login(accountName(approver, config.staffDomain), password);
  } catch (error) {
    if (error.offline || error.status === 0) fail(OFFLINE, 'password');
    if ([400, 401, 403].includes(error.status)) fail('That name and password do not match.', 'password');
    throw error;
  }
  if (!own.user) fail('This account asks for a second step to sign in, so it cannot approve here.', 'approver');
  return own;
}

/** In the practice copy nobody has a password, so the person chosen gives the approval as if signed in. */
const practising = (store, person) => {
  const as = { id: person.UserId, name: person.Name, role: person.Position, roles: [person.Position] };
  return { ...as, give: (steps) => actAs(store, as, (own) => own.batch(steps)) };
};

/** Gives { approvedBy, name, as }: the staff entry that goes on record, and who sends the approval. Hand `as` to withApproval. */
export async function approve({ approver, password } = {}, { store, ctx, staff, second = false }) {
  if (mayApprove(ctx.user) && !second) {
    const me = staffOf(staff, ctx.user);
    if (!mayGive(me)) fail('To approve, your own name must be in the staff list as Owner or Supervisor, and linked to your sign-in. Setup, Staff says how.');
    return { approvedBy: me.id, name: me.Name, as: null };
  }
  if (isPractice(store)) {
    const person = giversIn(staff).find((p) => p.id === approver) ?? fail('Choose who agreed.', 'approver');
    return { approvedBy: person.id, name: person.Name, as: practising(store, person) };
  }
  if (isOffline(store)) fail(OFFLINE, 'password');
  const own = await signInAs({ approver, password }, ctx);
  if (own.user.id === ctx.user.id) fail('Another person has to approve this.', 'approver');
  const person = staffOf(staff, own.user);
  if (!mayGive(person)) fail(`${own.user.name} is not in the staff list as Owner or Supervisor.`, 'approver');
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
