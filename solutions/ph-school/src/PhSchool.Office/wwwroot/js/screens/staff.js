import { get, newId, post, put } from '../api.js';
import { button, done, fill, h, linkButton, message, table, top } from '../dom.js';
import { panel } from '../editor.js';
import { form } from '../form.js';
import { leave } from '../signin.js';
import { afterUpdate } from './newschool.js';

const PASSWORD = 'At least 12 characters, with a capital, a small letter, a number and a sign such as a period.';
const FIRST_PASSWORD = `${PASSWORD} Tell it to them yourself. They change it under My account.`;
const HERE = 'Active';
const OF_THE_SCHOOL = '7b1f0c10-';
const shortRole = name => name.replace(/^School /, '');
const people = async () => (await get('/api/tenants/members?pageSize=100')).items;

async function draw(office) {
  const [list, given] = await Promise.all([people(), get('/api/tenants/members/roles?pageSize=100')]);
  const roles = given.items.filter(r => r.id.startsWith(OF_THE_SCHOOL));
  const box = h('div', { id: 'people' });
  const roleName = id => shortRole(given.items.find(r => r.id === id)?.name ?? 'Another role');
  const show = (list, news, open) => {
    const again = async (text, wrong) => { show(await people(), wrong ? message(text, wrong) : done(text)); box.querySelector('.done,.message').focus(); };
    const start = node => { show(list, null, node); box.querySelector('.panel input,.panel select').focus(); };
    const back = () => show(list);
    fill(box, news && h('div.space-below', null, news), open,
      !open && h('p.actions.space-below', null, button('Add a person', () => start(adding(roles, again, back)), { id: 'add-person' })),
      table({ id: 'staff' }, [
        { label: 'Sign-in name', cell: m => m.username },
        { label: 'Role', cell: m => m.roleIds.map(roleName).join(', ') || 'None' },
        { label: 'Can sign in', cell: m => m.status === HERE ? 'Yes' : 'No' },
        { label: '', cell: m => m.userId === office.me.userId ? 'This is you' : h('span.pair', null,
          linkButton('Change', () => start(changing(m, roles, again, back)), { 'aria-label': `Change ${m.username}`, 'data-change': m.username }),
          linkButton('New password', () => start(resetting(m, again, back)), { 'aria-label': `New password for ${m.username}`, 'data-reset': m.username })) },
      ], [...list].sort((a, b) => a.username.localeCompare(b.username))));
  };
  show(list);
  return [top('Staff', 'Who works here and what each may see. Everybody signs in with their own name.'), box, office.me.can('set_up_school') && afterUpdate()];
}

const roleFields = (roles, held = []) => {
  const options = roles.map(r => [r.id, shortRole(r.name)]);
  const own = held.filter(id => roles.some(r => r.id === id));
  return [
    { name: 'role', label: 'Role', type: 'choice', options, value: own[0], required: true, hint: 'It decides what this person sees and can change.' },
    { name: 'second', label: 'Second role', type: 'choice', options, value: own[1] },
  ];
};
const chosen = ({ role, second }) => [...new Set([role, second].filter(Boolean))];

const adding = (roles, again, cancel) => panel('Add a person', form({
  fields: [
    { name: 'email', label: 'E-mail, which is also the sign-in name', required: true, inputmode: 'email', hint: 'One address for each person. Nothing is sent to it.' }, ...roleFields(roles),
    { name: 'password', label: 'First password', type: 'password', required: true, autocomplete: 'new-password', hint: FIRST_PASSWORD },
  ],
  action: 'Add this person', cancel,
  async save(values, key) {
    const person = await post('/api/tenants/members', { email: values.email, roleIds: chosen(values) }, key);
    const wrong = await setPassword(person.userId, values.password);
    return () => again(wrong ? `${person.username} is added, but has no password yet. Press New password` : `${person.username} can sign in now.`, wrong);
  },
}));

// Null when it worked, or what is wrong with the password. The person is already added then.
async function setPassword(id, newPassword) {
  try {
    await post(`/api/users/${id}/password`, { newPassword }, newId());
    return null;
  } catch (problem) {
    if (!problem.reasons) throw problem;
    return problem.reasons.map(r => r.text);
  }
}

const changing = (m, roles, again, cancel) => panel(`Change ${m.username}`, form({
  fields: [...roleFields(roles, m.roleIds), { name: 'signsIn', label: 'Can sign in', type: 'yesno', value: m.status === HERE, required: true, hint: 'Choose No on the day somebody leaves. Their work stays under their name.' }],
  action: 'Save the change', cancel,
  async save(values, key) {
    const others = m.roleIds.filter(id => !roles.some(r => r.id === id));
    await put(`/api/tenants/members/${m.userId}`, { roleIds: [...others, ...chosen(values)], status: values.signsIn ? HERE : 'Suspended' }, key);
    return () => again(`The change to ${m.username} is saved.`);
  },
}));

const resetting = (m, again, cancel) => panel(`New password for ${m.username}`, form({
  fields: [{ name: 'newPassword', label: 'New password', type: 'password', required: true, autocomplete: 'new-password', hint: FIRST_PASSWORD }],
  action: 'Set this password', cancel,
  async save(values, key) {
    await post(`/api/users/${m.userId}/password`, values, key);
    return () => again(`${m.username} has a new password.`);
  },
}));

export const staff = { id: 'staff', label: 'Staff', shows: me => me.can('manage_tenant_members'), draw };

// Everybody's own name and password. It has a button beside "Sign out" and no tab.
export const account = {
  id: 'account', label: 'My account', shows: () => true, hidden: true,
  async draw(office) {
    const { me } = office;
    const news = h('div');
    const name = form({
      fields: [{ name: 'displayName', label: 'Your name, as others see it', value: me.displayName, required: true, max: 100 }],
      action: 'Save the name',
      async save({ displayName }, key) {
        const saved = await put('/api/me/profile', { displayName }, key);
        return () => { me.displayName = saved.displayName; office.drawTools(); fill(news, done('Your name is saved.')); news.firstChild.focus(); };
      },
    });
    const password = form({
      fields: [
        { name: 'currentPassword', label: 'Password you have now', type: 'password', required: true, autocomplete: 'current-password' },
        { name: 'newPassword', label: 'New password', type: 'password', required: true, autocomplete: 'new-password', hint: PASSWORD },
        { name: 'repeated', label: 'New password again', type: 'password', required: true, autocomplete: 'new-password' },
      ],
      action: 'Change my password',
      check: v => v.newPassword === v.repeated ? [] : [{ field: 'repeated', text: 'This is not the same as the new password.' }],
      async save({ currentPassword, newPassword }, key) {
        await post('/api/me/password', { currentPassword, newPassword }, key);
        return leave;
      },
    });
    return [top('My account', `Signed in as ${me.username}.`), h('div.stacked', null, news, h('section', null, h('h3', { class: 'space-below' }, 'Name'), name),
      h('section', null, h('h3', null, 'Password'), h('p.space-below', null, 'You sign in again with the new one. Every other place where you are signed in is closed too.'), password))];
  },
};
