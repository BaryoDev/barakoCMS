import { html, Columns, Panel, Stack, TextInput } from '../../../shell/kit.mjs';
import { SetupList } from './setup-list.mjs';

const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const staff = {
  type: 'staff', title: 'Staff', one: 'a person', intro: 'The people whose names go on shifts, approvals and prints.', sort: 'Name',
  columns: () => [{ key: 'Name', title: 'Name' }, { key: 'Position', title: 'Position' }, { key: 'UserId', title: 'Can sign in', value: (r) => (r.UserId ? 'Yes' : 'No') }],
  toForm: (r) => ({ Name: r?.Name ?? '', Position: r?.Position ?? '' }),
  toData: (v) => ({ Name: v.Name.trim(), Position: v.Position.trim() }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another person has this name. Add a middle initial.' }),
  fields: (form) => html`<${Columns} min=${200}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Position" ...${form.field('Position')} /><//>`,
};
const COMMAND = { display: 'block', overflowWrap: 'anywhere', marginTop: '4px' };
const TOOL = 'node tools/setup-business.mjs';
const STEPS = [
  ['Somebody new', 'Write the name, position and sign-in name in the staff file. The position decides what they may do. Run this again: it adds only who is new, and puts the first password in the password file.', `${TOOL} --staff staff.csv`],
  ['A forgotten password', 'This makes a new one and puts it in the password file. Give it to that person only.', `${TOOL} --new-password maria`],
  ['Somebody who left', 'Make a new password the same way and give it to nobody. Every device they used is signed out.', `${TOOL} --new-password maria`],
];

/** Only an administrator of the server may make accounts, so this says what to ask for and does not pretend to do it. */
const SignIns = () => html`<${Panel} title="Who can sign in"><${Stack}>
  <p>Accounts are made on the server by its administrator, not from this page. Ask the person who looks after the server. In the folder of the suite they do this:</p>
  <ol style=${{ display: 'grid', gap: 'var(--gap)', margin: 0, paddingLeft: '1.4em', maxWidth: '70ch' }}>${STEPS.map(([title, words, command]) => html`<li key=${title}><strong>${title}.</strong> ${words}<code style=${COMMAND}>${command}</code></li>`)}</ol>
  <p class="hint">Changing a position in the list above does not change what that person may do. Everybody changes their own password in Setup, My account.</p>
<//><//>`;

export const SetupStaff = (props) => html`<${SetupList} ...${props} ...${staff} after=${html`<${SignIns} />`} />`;
