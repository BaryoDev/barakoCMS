// More of the hotel on a running barakoCMS: hours without internet, every report and setup page for each role, and the own password.
// hotel-live.mjs says how to run it. Four guest rooms must be free.
import assert from 'node:assert/strict';
import { check } from './hotel-browser.mjs';
import { agreedBy, allOnDevice, charge, isLive, meantToHappen, oneAddress, passwords, shiftOpen, signInAs, skipped, supervisorAtWork, walkIn } from './hotel-live.mjs';

const REPORTS = ['Front desk', 'Supervisor'];
const AT_LEAST = { 'Front desk': 10, Supervisor: 25 };
const NO_ACCOUNTS = 403;
const A_MINUTE = 61000;

async function offlineHours(hotel) {
  const { page, main, dialog, keep, button, box, sees, closed, text } = hotel;
  const guest = `Net${Date.now().toString(36)}`;
  const status = page.locator('.rail-foot button:visible, .top button:visible').first();
  const said = async () => `${await status.innerText()} ${await status.getAttribute('aria-label')}`;
  const heading = (name) => page.getByRole('heading', { name }).waitFor();
  const supervisor = await supervisorAtWork();
  const before = (await supervisor.taken()).length;
  await shiftOpen(hotel);
  await walkIn(hotel, `Ana ${guest}`);
  await button(/^Save and check in/).click();
  await heading(`Ana ${guest}`);
  await allOnDevice(page);

  await page.context().setOffline(true);
  await charge(hotel, 'Restaurant', '200');
  await main.getByRole('button', { name: /^Open Restaurant/ }).click();
  await button('Void', dialog).click();
  await box('Why is it voided?', dialog).fill('Wrong room');
  await agreedBy(hotel, 'noel');
  await button('Void the charge', dialog).click();
  await dialog.getByText(/An approval needs the internet/).first().waitFor();
  await keep('approval-offline');
  await button('Go back', dialog).click();
  await closed();
  const left = (await text()).match(/Left to pay (?:PHP )?([\d,]+\.\d\d)/)[1];
  await button(/^Take payment/).click();
  await button(/^Exact/, dialog).click();
  await button(/^Save the payment/, dialog).click();
  await closed();
  await main.getByLabel('How the total is made up').getByText(/Left to pay (?:PHP )?0\.00/).or(main.getByText('Nothing is left to pay')).first().waitFor();

  await walkIn(hotel, `Ben ${guest}`);
  await button(/^Save and check in/).click();
  await heading(`Ben ${guest}`);
  await sees(/New bill, number follows/);
  assert.doesNotMatch(await text(page.locator('body')), /undefined/);
  await keep('booked-offline');
  await page.reload();
  await heading(`Ben ${guest}`);
  assert.match(await said(), /waiting/, 'What was entered is still waiting after a reload.');

  await page.context().setOffline(false);
  await page.waitForFunction(() => [...document.querySelectorAll('.rail-foot button, .top button')].some((b) => /Connected/.test(`${b.innerText} ${b.ariaLabel}`)), null, { timeout: 90000 });
  assert.doesNotMatch(await said(), /waiting|not accepted/);
  meantToHappen(hotel.problems, /ERR_INTERNET_DISCONNECTED|Failed to fetch/);
  await hotel.go('#hotel-bookings');
  await box('Search').fill(guest);
  await sees(/^2 bookings$/);
  assert.equal((await supervisor.taken()).length, before, 'Nothing went into the drawer of somebody else.');
  await main.getByRole('button', { name: new RegExp(`Ana ${guest}`) }).first().click();
  await heading(`Ana ${guest}`);
  assert.ok((await text()).includes(left), 'The payment made without internet is on the bill.');
  await main.getByRole('button', { name: /^Open Restaurant/ }).click();
  await button('Void', dialog).click();
  await box('Why is it voided?', dialog).fill('Wrong room');
  await agreedBy(hotel, 'noel');
  await button('Void the charge', dialog).click();
  await closed();
  await main.getByRole('button', { name: /^Open Restaurant/ }).waitFor({ state: 'detached' });
  await keep('approved');
}

const everyPage = (role) => async ({ page, main, dialog, go, keep, problems }) => {
  const links = () => page.locator('nav a[href^="#"]').evaluateAll((found) => found.map((a) => a.getAttribute('href')));
  const wanted = new Set();
  await main.locator('h1').first().waitFor();
  for (const part of (await links()).filter((h) => /^#(hotel|reports|setup)-/.test(h))) {
    await go(part);
    // The menu follows a moment after the address.
    await page.waitForTimeout(1500);
    await main.locator('h1').first().waitFor();
    const menu = page.getByRole('button', { name: /^All .* screens$/ });
    if (await menu.isVisible()) await menu.click();
    for (const h of await links()) if (h.startsWith(`${part.split('-')[0]}-`)) wanted.add(h);
    if (await dialog.count()) await page.keyboard.press('Escape');
  }
  assert.ok(wanted.size >= AT_LEAST[role], `${role} has ${wanted.size} pages`);
  for (const hash of wanted) {
    await go(hash);
    await page.waitForFunction((h) => location.hash === h, hash);
    await main.locator('h1').first().waitFor();
    await main.getByText('Getting the list...').first().waitFor({ state: 'detached' });
    await page.waitForTimeout(700);
    const words = await main.innerText();
    assert.doesNotMatch(words, /could not be read|could not be opened|is not allowed|went wrong/i, `${hash} as ${role}`);
    assert.deepEqual(problems, [], `${hash} as ${role}`);
    await keep(hash.slice(1));
  }
  console.log(`     ${role} opened ${wanted.size} pages`);
};

/** To another one and back, so that the password file stays right. */
async function ownPassword({ problems, page, go, keep, button, box, sees, main }) {
  const old = passwords.for('carla');
  const another = `Quiet-River-${Date.now()}`;
  await go('#setup-my-account');
  const change = async (from, to) => {
    await box('Present password').fill(from);
    await box('New password').fill(to);
    await box('New password again').fill(to);
    await button('Change my password').click();
  };
  await change('Not-The-Password-1', another);
  await sees('This is not your present password.');
  meantToHappen(problems, /401/);
  await keep('my-account');
  for (const [from, to] of [[old, another], [another, old]]) {
    // The server takes only so many sign-ins a minute.
    await page.waitForTimeout(A_MINUTE);
    await change(from, to);
    await sees('Your password is changed');
    // What the page was reading while its session ended is refused, and nothing else.
    if (problems.length) meantToHappen(problems, /401|Please sign in again/);
    await page.reload();
    await main.getByLabel(/^Present password/).waitFor();
    assert.equal(await main.getByText('Your password is changed').count(), 0, 'It says so once.');
  }
  await go('#hotel-bookings');
  await sees(/booking/);
}

/** An owner has no say over sign-ins on the server, which is why Setup, Staff only tells what to ask for. */
async function ownerAsks({ problems, page, go, sees }) {
  await go('#setup-staff');
  await sees('Who can sign in');
  const answers = await page.evaluate(async () => {
    const { token, user } = JSON.parse(localStorage.getItem('suite:server-session'));
    const ask = (path, body) => fetch(path, { method: 'POST', headers: { 'content-type': 'application/json', authorization: `Bearer ${token}` }, body: JSON.stringify(body) }).then((r) => r.status);
    const unused = crypto.randomUUID();
    return [
      await ask('/api/tenants/members', { email: 'new.person@staff.invalid', username: 'new.person', password: unused, roleIds: [] }),
      await ask(`/api/users/${user.id}/password`, { newPassword: unused }),
    ];
  });
  assert.deepEqual(answers, [NO_ACCOUNTS, NO_ACCOUNTS]);
  meantToHappen(problems, /403/);
}

if (!isLive) skipped('a day on a server');
else {
  const site = await oneAddress();
  const wanted = process.argv[2] ?? '';
  const checks = [
    ['offline', 'hours without internet at the front desk', offlineHours, 'carla'],
    ...REPORTS.map((role, i) => [`pages-${i}`, `every report and setup page as ${role}`, everyPage(role), ['carla', 'noel'][i]]),
    ['password', 'the own password is changed', ownPassword, 'carla'],
    ['owner', 'an owner cannot make sign-ins', ownerAsks, 'liza'],
  ];
  for (const [name, title, steps, who] of checks.filter(([name]) => name.startsWith(wanted))) await check(name, title, steps, { site, signIn: signInAs(who) });
  await site.close();
}
