// Setup on a running barakoCMS: the commands of tools/setup-business.mjs about one person, because what Setup, Staff says has to be true, and the settings of the owner.
//   SUITE_SERVER=http://127.0.0.1:5141 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/setup-server.test.mjs
// The server has to be empty, and to allow many sign-ins from one address.
import { test, before } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { ApiStore } from '../web/engine/api-store.mjs';
import { packageDocument } from '../web/package/suite.mjs';
import { today } from '../web/shell/dates.mjs';
import { PasswordFile, STAFF_DOMAIN, Server, aboutOnePerson, setUpBusiness } from '../tools/setup-business.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD } = process.env;
const live = (name, fn) => test(name, { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set' }, fn);
const passwords = SUITE_SERVER && new PasswordFile(join(mkdtempSync(join(tmpdir(), 'suite-staff-')), 'passwords.csv'));
const plan = { server: SUITE_SERVER, admin: SUITE_USER, password: SUITE_PASSWORD, passwords: () => passwords };
const tool = (what, text) => aboutOnePerson(plan, what, text);

async function signIn(name) {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(`${name}@${STAFF_DOMAIN}`, passwords.for(name));
  return store;
}
const refusedWith = (...codes) => (error) => codes.includes(error.status) || assert.fail(`${error.status}: ${error.message}`);
const person = async (store, name) => (await store.list('staff')).find(({ data }) => data.Name === name);
const save = (store, type, data) => {
  const id = crypto.randomUUID();
  return store.batch([{ op: 'create', contentType: type, id, data: { ...data, ...(type === 'shift' && { Key: id }) } }], { key: crypto.randomUUID() });
};
const openShift = (store, Cashier, Drawer) => save(store, 'shift', { Cashier, Drawer, BusinessDate: today(), OpenedAt: new Date().toISOString(), OpeningCash: 0 });

let owner;
before(async () => {
  if (!SUITE_SERVER) return;
  await setUpBusiness({
    ...plan, kind: 'hotel', vat: true, from: '2025-01-01', business: { Name: 'Example Inn' },
    staff: 'Name,Position,SignIn\nLiza Ramos,Owner,liza\nNoel Baguio,Supervisor,noel\nMaria Reyes,Front desk,maria\nJun Abella,Front desk,jun\nMercy Olan,Housekeeping,mercy\n',
  }, () => {});
  owner = await signIn('liza');
});

live('The staff list says from the start who signs in as what', async () => {
  const { data } = await person(owner, 'Maria Reyes');
  assert.deepEqual([data.SignIn, data.Role, data.SignInLockedAt ?? null, data.Inactive ?? false], ['maria', 'Front desk', null, false]);
});

live('An owner may not lock a sign-in or give a role on the server, so the screen must send them to the administrator', async () => {
  const { data } = await person(owner, 'Maria Reyes');
  const asOwner = await new Server(SUITE_SERVER).signIn(`liza@${STAFF_DOMAIN}`, passwords.for('liza'));
  await assert.rejects(asOwner.call('POST', `/api/users/${data.UserId}/block`, {}), /403/);
  await assert.rejects(asOwner.call('PUT', `/api/tenants/members/${data.UserId}`, { roleIds: [] }), /403/);
  await assert.rejects(asOwner.call('GET', '/api/tenants/members'), /403/);
});

live('A name marked as having left opens no shift and approves nothing, but the person can still sign in', async () => {
  const noel = await person(owner, 'Noel Baguio');
  const store = await signIn('noel');
  const approve = (by) => save(by, 'approval', { Action: 'Refund', Subject: 'S-1', ApprovedBy: noel.id, Reason: 'Test', BusinessDate: today() });
  await approve(store);
  await owner.update(noel.id, { ...noel.data, Inactive: true });
  const again = await signIn('noel');
  assert.ok((await again.list('staff')).length >= 5, 'signs in and reads as before');
  await assert.rejects(approve(again), /marked as having left/);
  await assert.rejects(openShift(again, noel.id, 'Office'), /marked as having left/);
  await owner.update(noel.id, { ...noel.data, Inactive: false });
  await approve(again);
  await openShift(again, noel.id, 'Office');
});

live('--left locks the sign-in at once, also where they are signed in already, and --back opens it again', async () => {
  const maria = await person(owner, 'Maria Reyes');
  const phone = await signIn('maria');
  await openShift(phone, maria.id, 'Front desk');
  const { refreshToken } = phone.session;
  assert.ok(refreshToken, 'the phone could stay signed in by itself');

  const told = await tool('left', 'maria');
  assert.match(told.join(' '), /Maria Reyes can no longer sign in as maria.*marked as having left.*Shift .* is still open in this name/);
  await assert.rejects(phone.list('staff'), refusedWith(401));
  await assert.rejects(signIn('maria'), refusedWith(400, 401, 403));
  const renewed = await fetch(`${SUITE_SERVER}/api/auth/refresh`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ refreshToken }) });
  assert.ok([400, 401, 403].includes(renewed.status), `${renewed.status}`);
  const shown = (await person(owner, 'Maria Reyes')).data;
  assert.equal(shown.Inactive, true);
  assert.ok(Date.now() - Date.parse(shown.SignInLockedAt) < 60_000);

  await tool('left', 'maria');
  assert.equal((await person(owner, 'Maria Reyes')).data.SignInLockedAt, shown.SignInLockedAt, 'a second time keeps the day it was locked');
  await tool('new-password', 'maria');
  await assert.rejects(signIn('maria'), refusedWith(400, 401, 403), 'a new password does not open it');

  await tool('back', 'maria');
  assert.ok((await (await signIn('maria')).list('staff')).length >= 5);
  const back = (await person(owner, 'Maria Reyes')).data;
  assert.deepEqual([back.SignInLockedAt ?? null, back.Inactive], [null, false]);
});

live('--role changes what somebody may do, also where they are signed in already, and the staff list says so', async () => {
  const mercy = await person(owner, 'Mercy Olan');
  const tablet = await signIn('mercy');
  await assert.rejects(openShift(tablet, mercy.id, 'Annex'), refusedWith(403));
  await tool('role', 'mercy=front desk');
  await openShift(tablet, mercy.id, 'Annex');
  const { data } = await person(owner, 'Mercy Olan');
  assert.deepEqual([data.Role, data.Position], ['Front desk', 'Front desk']);
  await save(tablet, 'customer', { LastName: 'Test' });
  await tool('role', 'mercy=Housekeeping');
  await assert.rejects(save(tablet, 'customer', { LastName: 'Test' }), refusedWith(403));
  await assert.rejects(tool('role', 'mercy=Boss'), /'Boss' is not a role here\. Use one of .*Front desk/);
});

live('--sign-in gives an account to somebody whom the owner added on the screen', async () => {
  await save(owner, 'staff', { Name: 'Dan Lim', Position: 'Cashier' });
  assert.match((await tool('sign-in', 'dan lim=dan')).join(' '), /Dan Lim signs in as dan and works as Cashier/);
  const { id, data } = await person(owner, 'Dan Lim');
  assert.deepEqual([data.SignIn, data.Role], ['dan', 'Cashier']);
  await openShift(await signIn('dan'), id, 'Bar');
  await assert.rejects(tool('sign-in', 'Dan Lim=daniel'), /has a sign-in already: dan/);
  await assert.rejects(tool('sign-in', 'Nobody=nobody'), /not on the staff list/);
});

live('The last owner who can sign in is never locked out', async () => {
  await assert.rejects(tool('left', 'liza'), /only owner who can sign in/);
  await assert.rejects(tool('role', 'liza=Cashier'), /only owner who can sign in/);
  assert.ok((await owner.list('staff')).length >= 5);
});

live('The owner switches a way to pay off and sets the amounts of the till, and a supervisor may do neither', async () => {
  const supervisor = await signIn('noel');
  const [cheque, settings] = [(await owner.list('payMethod')).find(({ data }) => data.Kind === 'Cheque'), (await owner.list('shopSetting'))[0]];
  const changes = [[cheque, { Inactive: true }], [settings, { BasicWeeklyCap: 3000, CreditDays: 20, UnsavedNeedsApproval: false, ConfirmedBy: 'Example' }]];
  for (const [entry, change] of changes) {
    await assert.rejects(supervisor.update(entry.id, { ...entry.data, ...change }), refusedWith(403));
    await owner.update(entry.id, { ...entry.data, ...change }, { version: entry.version });
    const { data } = await supervisor.get(entry.id);
    assert.deepEqual(Object.keys(change).map((name) => data[name]), Object.values(change));
  }
});
