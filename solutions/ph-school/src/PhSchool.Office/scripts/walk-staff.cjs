// Adding a person, their first sign-in with a password of their own, and the day they leave.
const fs = require('node:fs');

const FIRST = 'Sample.first.12345';
const OWN = 'Sample.own.1234567';

async function people(world, t) {
  const file = process.env.PHSCHOOL_ADMIN_PASSWORD_FILE;
  if (!file) return;
  const admin = await t.office('admin', 'sample-one', { name: 'admin', password: fs.readFileSync(file, 'utf8').trim() });
  const email = `kunwari.${world.run}@sample-one.example`;
  await admin.tab('Staff');
  const row = page => page.locator('#staff tbody tr', { hasText: email });
  t.is('nobody changes their own place', await admin.page.locator('[data-change=admin]').count(), 0);
  await t.press(admin.page, '#add-person');
  await admin.field('email', email);
  await admin.field('role', { label: 'Teacher' });
  await admin.field('password', 'too short');
  await admin.shot('add-a-person');
  await t.press(admin.page, '.panel button[type=submit]');
  admin.refusals = 1;
  t.ok('a weak password is told, with what to do next', /is added, but has no password yet. Press New password[^]*12 characters/.test(await t.text(admin.page, '#people .message')));
  await t.press(admin.page, `[data-reset="${email}"]`);
  await admin.field('newPassword', FIRST);
  await t.press(admin.page, '.panel button[type=submit]');
  await t.saved(admin.page);
  t.ok('the person is on the list', /Teacher[^]*Yes/.test(await row(admin.page).innerText()));
  await admin.shot('staff');

  await ownPassword(world, t, email);

  await t.press(admin.page, `[data-change="${email}"]`);
  await admin.field('role', { label: 'Cashier' });
  await admin.field('signsIn', { label: 'No' });
  await t.press(admin.page, '.panel button[type=submit]');
  await t.saved(admin.page);
  t.ok('the change is shown', /Cashier[^]*No/.test(await row(admin.page).innerText()));
  t.is('and the person is kept out', (await signIn(world, email, OWN)).status, 401);
  await t.press(admin.page, '#after-update');
  t.is('nothing is missing in this version', await t.text(admin.page, '#updated'), 'Nothing was missing.');
  await admin.end();
  await newSchool(world, t, file);
  const teacher = await t.office('teacher');
  t.is('a teacher has no list of staff', await teacher.page.locator('#tabs >> text="Staff"').count(), 0);
  await teacher.end();
}

const signIn = (world, username, password) => fetch(`${world.URL}/api/auth/login`, { method: 'POST', headers: { 'X-Tenant': 'sample-one', 'Content-Type': 'application/json' }, body: JSON.stringify({ username, password }) });

async function ownPassword(world, t, email) {
  const o = await t.office('new', 'sample-one', { name: email, password: FIRST });
  const { page } = o;
  t.is('a new teacher finds the screens of a teacher', await page.locator('#tabs a').allInnerTexts(), ['Classes', 'Attendance', 'Report cards']);
  await t.press(page, '#my-account');
  await o.field('displayName', 'Kunwari Bagong Guro');
  await t.press(page, '#view form:has([data-field=displayName]) button[type=submit]');
  await t.saved(page);
  t.ok('the name is used at once', (await t.text(page, '#who')).includes('Kunwari Bagong Guro'));
  await o.field('currentPassword', FIRST);
  await o.field('newPassword', OWN);
  await o.field('repeated', `${OWN}x`);
  const change = '#view form:has([data-field=newPassword]) button[type=submit]';
  await t.press(page, change);
  t.ok('two that differ are told', (await t.text(page, '#view')).includes('not the same as the new password'));
  await o.shot('my-account');
  await o.field('repeated', OWN);
  await page.click(change);
  await page.waitForSelector('[data-field=username]');
  t.is('the old password is closed and the new one works', [(await signIn(world, email, FIRST)).status, (await signIn(world, email, OWN)).status], [401, 200]);
  t.is('nothing of it is kept', await page.evaluate(() => sessionStorage.length), 0);
  await page.context().close();
}

async function newSchool(world, t, file) {
  const school = `kunwari-${world.run}`;
  const password = fs.readFileSync(file, 'utf8').trim();
  const o = await t.office('admin', school, { name: 'admin', password, waitFor: '#another-school' });
  const { page } = o;
  t.ok('a mistyped name is told before anything is made', (await t.text(page, '#view')).includes(`There is no school called ${school} yet`));
  t.is('and no other screen opens', await page.locator('#tabs a').count(), 0);
  await o.shot('new-school');
  await o.field('name', 'Kunwari School (made up)');
  await page.click('form button[type=submit]');
  await page.waitForSelector('#tabs a');
  await t.quiet(page);
  t.is('the new school opens', await t.text(page, '#school'), 'Kunwari School (made up)');
  await o.tab('Staff');
  t.is('with nobody but admin in it', await page.locator('#staff tbody tr').count(), 1);
  await t.press(page, '#add-person');
  t.is('and the roles of a school to give', (await page.locator('[data-field=role] option').allInnerTexts()).slice(1).sort(), ['Auditor', 'Cashier', 'Health Officer', 'Principal', 'Registrar', 'Teacher']);
  await t.press(page, '.panel button:text("Cancel")');
  await o.tab('School set-up');
  await t.press(page, '[data-add=school-year]');
  await o.field('StartYear', '2027');
  await o.field('AgeCutOff', '2027-10-31');
  await t.press(page, '#list-school-year .panel button[type=submit]');
  await o.tab('Vouchers');
  t.is('without billing lines the check never shows a clean result', await t.text(page, '#check-counts'), 'Nothing to check yet: no billing lines for this school year.');
  await o.shot('nothing-to-check');
  o.refusals = 1;
  await o.end();
}

module.exports = { people };
