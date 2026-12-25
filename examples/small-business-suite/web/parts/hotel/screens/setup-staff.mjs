import { html, Checkbox, Columns, Notice, Panel, Stack, StatusTag, TextInput, showDate } from '../../../shell/kit.mjs';
import { CLOSED_SHIFT, stillIn } from '../../../engine/still-in.mjs';
import { packageDocument } from '../../../package/suite.mjs';
import { dayOf } from '../../../shell/dates.mjs';
import { visibleParts } from '../../../shell/registry.mjs';
import { fail } from '../commands/common.mjs';
import { flat } from './common.mjs';
import { SetupList, saveEntry } from './setup-list.mjs';

const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const Command = ({ children }) => html`<code style=${{ display: 'block', overflowWrap: 'anywhere', marginTop: '4px' }}>node tools/setup-business.mjs ${children}</code>`;

/** The roles that have work on a menu of this kind of business. */
const rolesFor = (ctx) => Object.keys(packageDocument.roles).filter((role) => visibleParts(role, ctx.tenant?.parts).some((part) => part.id !== 'setup'));
const roleOf = (position) => Object.keys(packageDocument.roles).find((role) => same(role, position));
const signInOf = (person) => person.SignIn ?? 'their-sign-in-name';
/** maria for Maria Reyes: a first idea, which whoever runs the command may change. */
const suggested = (name) => name.trim().toLowerCase().split(/\s+/)[0].normalize('NFD').replace(/[^a-z0-9]/g, '') || 'maria';

/** What is known about the sign-in of somebody. It never says that access has ended unless the tool has locked it. */
export function accessOf(person) {
  if (!person.UserId) return { words: 'Cannot sign in', tone: 'neutral' };
  if (person.SignInLockedAt) return { words: `Locked on ${showDate(dayOf(person.SignInLockedAt), 'plain')}`, tone: 'neutral' };
  if (person.Inactive) return { words: 'Can still sign in', tone: 'bad' };
  return { words: `Can sign in${person.SignIn ? ` as ${person.SignIn}` : ''}`, tone: 'good' };
}
const isOpen = (person) => Boolean(person.UserId) && !person.SignInLockedAt;
/** The position is only a word on this list. The server goes by the role, so both must say the same. */
export const differs = (person) => isOpen(person) && !person.Inactive && Boolean(person.Role) && !same(person.Role, person.Position);

const StillOpen = ({ person }) => html`<${Notice} tone="bad" title=${`${person.Name} has left but can still sign in`}>Marking a name here does not lock the sign-in. Ask the person who looks after the server to do this now. It works at once, on every device.<${Command}>--left ${signInOf(person)}<//><//>`;
const OtherRole = ({ person }) => html`<${Notice} tone="wait" title=${`${person.Name} still works as ${person.Role}`}>The position on this list does not change what somebody may do. ${roleOf(person.Position)
  ? html`To let them work as ${roleOf(person.Position)}, ask the person who looks after the server to do this:<${Command}>--role "${signInOf(person)}=${roleOf(person.Position)}"<//>` : `Write ${person.Role} as the position again if nothing should change.`}<//>`;

/** Below the boxes of one person: what stands there now, and what is needed for the rest. */
function AboutSignIn({ person, ctx }) {
  if (!person.UserId) return html`<${Notice} tone="info" title="A name on this list cannot sign in yet">${roleOf(person.Position)
    ? html`If this person needs to sign in, save the name first. Then the person who looks after the server does this, and gives them the first password. What stands behind the = is the sign-in name.<${Command}>--sign-in "${person.Name.trim() || 'Maria Reyes'}=${suggested(person.Name)}"<//>`
    : `If this person needs to sign in, the position must be one of these: ${rolesFor(ctx).join(', ')}.`}<//>`;
  if (person.Inactive && isOpen(person)) return html`<${StillOpen} person=${person} />`;
  if (!person.Inactive && person.SignInLockedAt) return html`<${Notice} tone="wait" title="The sign-in is still locked">To open it again, the person who looks after the server does this:<${Command}>--back ${signInOf(person)}<//><//>`;
  if (differs(person)) return html`<${OtherRole} person=${person} />`;
  return html`<p class="hint">${accessOf(person).words}${person.Role && !person.Inactive ? ` and works as ${person.Role}` : ''}. ${person.Inactive ? 'What this person did keeps the name.' : 'For another role or a new password, look below the list.'}</p>`;
}

const roleWords = (person) => person.Role ?? (person.UserId ? 'Not known here yet' : '');
const columns = () => [
  { key: 'Name', title: 'Name' }, { key: 'Position', title: 'Position' },
  { key: 'Role', title: 'Works as', value: roleWords, render: (r) => (differs(r) ? html`<${StatusTag} tone="wait">${r.Role}<//>` : roleWords(r)) },
  { key: 'UserId', title: 'Sign-in', value: (r) => accessOf(r).words, render: (r) => (accessOf(r).tone === 'bad' ? html`<${StatusTag} tone="bad">${accessOf(r).words}<//>` : accessOf(r).words) },
];

const Warnings = ({ people }) => html`<${Stack}>${people.map((person) => (person.Inactive && isOpen(person) ? html`<${StillOpen} key=${person.id} person=${person} />` : differs(person) && html`<${OtherRole} key=${person.id} person=${person} />`))}<//>`;

export const checkPerson = (v, { all }) => ({
  Name: all.some((r) => same(r.Name, v.Name)) && 'Another person has this name. Add a middle initial.',
  here: !v.here && (v.isMe ? 'This is you. Another owner has to do that.' : same(v.Position, 'Owner') && !all.some((r) => same(r.Position, 'Owner') && !r.Inactive) && 'This is the only owner on the list.'),
});

/** A drawer is counted by somebody who is still there, so an open shift is closed before its cashier leaves the list. */
export async function savePerson(store, ctx, entry, v) {
  if (entry && !v.here && !entry.data.Inactive) {
    const [open] = await stillIn(store, 'shift', { where: { Cashier: entry.id }, state: 'Open', ended: CLOSED_SHIFT });
    if (open) fail(`${entry.data.Name} still has an open shift, ${open.data.Number ?? 'number follows'}. Count and close it first, in Shift.`, 'here');
  }
  await saveEntry(store, ctx, 'staff', entry, { Name: v.Name.trim(), Position: v.Position.trim(), Inactive: !v.here });
}

const STEPS = [
  ['Let somebody sign in who is on the list', 'The position on the list says what they may do. The first password goes into the password file.', '--sign-in "Maria Reyes=maria"'],
  ['A forgotten password', 'This makes a new one and puts it in the password file. Give it to that person only.', '--new-password maria'],
  ['Another role', 'What they may do changes at once, and the position on the list with it.', '--role "maria=Front desk"'],
  ['Somebody who left', 'The sign-in is locked at once, every device they used is signed out, and the name is marked on the list.', '--left maria'],
  ['Somebody who is back', 'This opens the sign-in again and takes the mark away.', '--back maria'],
  ['Several new people', 'Write name, position and sign-in name in the staff file. It adds only who is new.', '--staff staff.csv'],
];

/** Only an administrator of the server may make or lock accounts, so this says what to ask for and does not pretend to do it. */
const SignIns = () => html`<${Panel} title="Who can sign in"><${Stack}>
  <p>Accounts are made, changed and locked on the server by its administrator, not from this page. Ask the person who looks after the server. In the folder of the suite they do this:</p>
  <ol style=${{ display: 'grid', gap: 'var(--gap)', margin: 0, paddingLeft: '1.4em', maxWidth: '70ch' }}>${STEPS.map(([title, words, command]) => html`<li key=${title}><strong>${title}.</strong> ${words}<${Command}>${command}<//></li>`)}</ol>
  <p class="hint">Works as and Sign-in show what the server said when one of these was last done. Everybody changes their own password in Setup, My account.</p>
<//><//>`;

export const SetupStaff = (props) => html`<${SetupList} ...${props} type="staff" title="Staff" one="a person" intro="The people whose names go on shifts, approvals and prints." sort="Name" useWords=${['Works here', 'Has left']}
  columns=${columns} note=${(value) => value && html`<${Warnings} people=${value.entries.map(flat)} />`} check=${checkPerson}
  toForm=${(r) => ({ Name: r?.Name ?? '', Position: r?.Position ?? '', here: !r?.Inactive, isMe: Boolean(r?.UserId) && r.UserId === props.ctx.user.id })}
  save=${({ entry, values }) => savePerson(props.store, props.ctx, entry, values)}
  fields=${(form, lists, entry) => html`<${Columns} min=${200}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Position" hint=${`${rolesFor(props.ctx).join(', ')}, or any other word`} ...${form.field('Position')} /><//>
    ${entry && html`<${Checkbox} label="Works here" hint="Somebody who left opens no shift, approves nothing and is on no list to choose from. What they did keeps the name." ...${form.field('here')} />`}
    <${AboutSignIn} ctx=${props.ctx} person=${{ ...entry?.data, Name: form.values.Name, Position: form.values.Position.trim(), Inactive: !form.values.here }} />`}
  after=${html`<${SignIns} />`} />`;
