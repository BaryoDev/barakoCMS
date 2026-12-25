// Who may sign in and as what: the part of tools/setup-business.mjs that works on people. Only an administrator of the server may do this, so the
// owner reads the command in Setup, Staff. What was done is written on the staff entry, because the owner may not ask the server for it.

import { randomUUID } from 'node:crypto';

export const STAFF_DOMAIN = 'staff.invalid';

/** A mistake in what was asked for: shown as one line, without a trace. */
export class SetupError extends Error {}

export const emailOf = (signIn) => (signIn.includes('@') ? signIn : `${signIn}@${STAFF_DOMAIN}`).toLowerCase();
const signInOf = (email) => email.toLowerCase().replace(`@${STAFF_DOMAIN}`, '');
export const isSignInName = (text) => /^[a-z0-9._-]+(@[a-z0-9.-]+)?$/i.test(text);

async function everyPage(server, path) {
  const rows = [];
  for (let page = 1; ; page++) {
    const answer = await server.call('GET', `${path}?page=${page}&pageSize=100`);
    rows.push(...(answer.items ?? answer));
    if (!answer.hasNextPage) return rows;
  }
}

const rolesOn = (server) => everyPage(server, '/api/tenants/members/roles');

/** What the server knows of everybody: { userId, signIn, roleIds, roles, locked }. */
async function readPeople(server, roles) {
  const [members, users] = [await everyPage(server, '/api/tenants/members'), await everyPage(server, '/api/users')];
  const locked = new Set(users.filter((user) => user.blocked).map((user) => user.id));
  return members.map(({ userId, email, roleIds = [] }) => ({
    userId, signIn: signInOf(email ?? ''), roleIds, locked: locked.has(userId), roles: roles.filter(({ id }) => roleIds.includes(id)).map(({ name }) => name).sort(),
  }));
}

const same = (a, b) => (a ?? '') === (b ?? '');

/** Writes on each staff entry what the server says of that person, so that Setup, Staff shows it. `also` holds more to write, by user id. */
export async function recordAccess(server, store, also = {}) {
  const staff = (await everyPage(server, '/api/content-types')).find(({ name }) => name.toLowerCase() === 'staff');
  if (!staff?.fields.some(({ name }) => name === 'SignInLockedAt')) return false;
  const people = new Map((await readPeople(server, await rolesOn(server))).map((person) => [person.userId, person]));
  for (const entry of await store.list('staff')) {
    const person = people.get(entry.data.UserId);
    if (!person) continue;
    const SignInLockedAt = person.locked ? entry.data.SignInLockedAt ?? new Date().toISOString() : undefined;
    const known = { SignIn: person.signIn, Role: person.roles.join(', '), SignInLockedAt, ...also[person.userId] };
    if (Object.entries(known).some(([name, value]) => !same(entry.data[name], value))) await store.update(entry.id, { ...entry.data, ...known }, { version: entry.version });
  }
  return true;
}

const OLDER = 'The package on the server is an older edition, so Setup, Staff cannot show this. Bring it up to date with --upgrade, after a backup.';

/** The staff entry and the account of somebody, by the name they sign in with. */
async function find(server, store, signIn, roles) {
  const people = await readPeople(server, roles);
  const person = people.find((one) => emailOf(one.signIn) === emailOf(signIn));
  if (!person) throw new SetupError(`Nobody signs in as ${signIn}.`);
  const entry = (await store.list('staff')).find(({ data }) => data.UserId === person.userId);
  return { people, person, entry, name: entry?.data.Name ?? signIn };
}

function keepAnOwner(people, person) {
  const isOwner = (one) => one.roles.includes('Owner') && !one.locked;
  if (isOwner(person) && !people.some((one) => one !== person && isOwner(one))) throw new SetupError(`${person.signIn} is the only owner who can sign in. Give somebody else that role first.`);
}

/** Somebody left: the sign-in is locked at once, and the name is chosen for nothing new. Gives the lines to tell. */
export async function letGo(server, store, signIn) {
  const { people, person, entry, name } = await find(server, store, signIn, await rolesOn(server));
  keepAnOwner(people, person);
  await server.call('POST', `/api/users/${person.userId}/block`, {});
  const told = [`${name} can no longer sign in as ${person.signIn}, and every device they used is signed out.`];
  const shown = await recordAccess(server, store, { [person.userId]: { Inactive: true } });
  if (!entry) return [...told, `No name on the staff list belongs to ${person.signIn}. Look there, in Setup, Staff.`];
  const shifts = await store.list('shift', { where: { Cashier: entry.id }, state: 'Open' });
  return [...told, shown ? 'On the staff list the name is marked as having left. What they did keeps it.' : OLDER,
    ...shifts.map(({ data }) => `Shift ${data.Number ?? ''} at drawer ${data.Drawer} is still open in this name. The owner or a supervisor counts and closes it.`)];
}

/** Undoes letGo. The password they had works again. */
export async function takeBack(server, store, signIn) {
  const { person, name } = await find(server, store, signIn, await rolesOn(server));
  await server.call('POST', `/api/users/${person.userId}/unblock`, {});
  const shown = await recordAccess(server, store, { [person.userId]: { Inactive: false } });
  return [`${name} can sign in as ${person.signIn} again, with the password they had. --new-password ${person.signIn} makes a new one.`, ...(shown ? [] : [OLDER])];
}

function roleNamed(roles, known, text) {
  const here = roles.filter(({ name }) => known.includes(name));
  const role = here.find(({ name }) => name.toLowerCase() === text.toLowerCase());
  if (!role) throw new SetupError(`${text === '' ? 'The staff list has no position for this person, and it' : `'${text}'`} is not a role here. Use one of ${here.map(({ name }) => name).join(', ')}.`);
  return role;
}

function twoParts(text, example) {
  const parts = text.split('=').map((part) => part.trim());
  if (parts.length !== 2 || parts.includes('')) throw new SetupError(`Write it like this: ${example}`);
  return parts;
}

/** `maria=Supervisor`: what she may do from now on, and her position on the staff list. A role that is not one of the package stays. */
export async function giveRole(server, store, text, known) {
  const [signIn, wanted] = twoParts(text, '--role "maria=Front desk"');
  const roles = await rolesOn(server);
  const role = roleNamed(roles, known, wanted);
  const { people, person, entry, name } = await find(server, store, signIn, roles);
  if (role.name !== 'Owner') keepAnOwner(people, person);
  const others = person.roleIds.filter((id) => !roles.some((one) => one.id === id && known.includes(one.name)));
  await server.call('PUT', `/api/tenants/members/${person.userId}`, { roleIds: [...others, role.id] });
  if (entry && !await recordAccess(server, store, { [person.userId]: { Position: role.name } })) await store.update(entry.id, { ...entry.data, Position: role.name }, { version: entry.version });
  return [`${name}, who signs in as ${person.signIn}, now works as ${role.name}.`, ...(person.locked ? [`The sign-in is still locked. --back ${person.signIn} opens it.`] : ['They sign out and in again to see it on their screen.'])];
}

async function makeAccount(server, { Name, SignIn, roleId }, passwords) {
  if (!roleId) throw new SetupError(`The server has no role for ${Name}.`);
  const email = emailOf(SignIn);
  const { userId } = await server.call('POST', '/api/tenants/members', { email, roleIds: [roleId] });
  const password = passwords.for(SignIn);
  await server.call('POST', `/api/users/${userId}/password`, { newPassword: password });
  const person = await server.signIn(email, password);
  await person.call('PUT', '/api/me/profile', { displayName: Name });
  return userId;
}

/** `Maria Reyes=maria`: an account for somebody who is on the staff list already. The position there says what they may do. */
export async function giveSignIn(server, store, text, known, passwords) {
  const [name, typed] = twoParts(text, '--sign-in "Maria Reyes=maria"');
  const SignIn = typed.toLowerCase();
  if (!isSignInName(SignIn)) throw new SetupError(`The sign-in name '${typed}' may hold letters, digits, dots and dashes, or be an e-mail address.`);
  const staff = await store.list('staff');
  const entry = staff.find(({ data }) => data.Name.toLowerCase() === name.toLowerCase());
  if (!entry) throw new SetupError(`${name} is not on the staff list. Add the name in Setup, Staff first.`);
  if (entry.data.UserId) throw new SetupError(`${entry.data.Name} has a sign-in already${entry.data.SignIn ? `: ${entry.data.SignIn}` : ''}.`);
  const roles = await rolesOn(server);
  const taken = (await readPeople(server, roles)).find((one) => emailOf(one.signIn) === emailOf(SignIn));
  if (taken && staff.some(({ data }) => data.UserId === taken.userId)) throw new SetupError(`Somebody else signs in as ${SignIn}. Choose another name.`);
  const role = roleNamed(roles, known, entry.data.Position ?? '');
  const UserId = await makeAccount(server, { Name: entry.data.Name, SignIn, roleId: role.id }, passwords);
  await store.update(entry.id, { ...entry.data, UserId }, { version: entry.version });
  await recordAccess(server, store);
  return [`${entry.data.Name} signs in as ${SignIn} and works as ${role.name}. The first password is the last line of ${passwords.path}`];
}

export async function newPassword(server, signIn, passwords) {
  const member = (await everyPage(server, '/api/tenants/members')).find((candidate) => candidate.email?.toLowerCase() === emailOf(signIn));
  if (!member) throw new SetupError(`Nobody signs in as ${signIn}.`);
  await server.call('POST', `/api/users/${member.userId}/password`, { newPassword: passwords.for(signIn, { fresh: true }) });
}

/** An account counts as finished when the staff entry names it, so a run that was cut short is picked up where it stopped. */
export async function staffAccounts(server, store, staff, passwords, tell) {
  const entries = new Map((await store.list('staff')).map((entry) => [entry.data.Name.toLowerCase(), entry]));
  const roles = await rolesOn(server);
  for (const { Name, Position, SignIn } of staff) {
    const entry = entries.get(Name.toLowerCase());
    if (entry && (SignIn === '' || entry.data.UserId)) {
      tell('kept', `${Name}, ${entry.data.Position ?? Position}`);
      continue;
    }
    const UserId = SignIn === '' ? undefined : await makeAccount(server, { Name, SignIn, roleId: roles.find((role) => role.name === Position)?.id }, passwords());
    if (entry) await store.update(entry.id, { ...entry.data, UserId });
    else await store.batch([{ op: 'create', contentType: 'staff', id: randomUUID(), data: { Name, Position, UserId } }], { key: randomUUID() });
    tell('added', `${Name}, ${Position}${UserId ? `, signs in as ${SignIn}` : ''}`);
  }
}
