// The hotel screens in a browser against a running barakoCMS that tools/setup-business.mjs prepared. The checks that use this are skipped unless both are set:
//   SUITE_SERVER=http://127.0.0.1:5005 SUITE_PASSWORDS=~/suite-passwords.csv node tests/browser/hotel-server.spec.mjs
// Prepare it with --kind full: a smaller package answers 400 once for each type it does not have, and these checks take that for a fault. That is what
// smaller-server.spec.mjs looks at. The people are carla (front desk), noel (supervisor) and liza (owner), as in deploy/staff.example.csv.
// A run leaves its entries, so use a server made for trying.
import assert from 'node:assert/strict';
import http from 'node:http';
import { randomUUID } from 'node:crypto';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { openShift } from '../../web/parts/hotel/commands.mjs';
import { today } from '../../web/shell/dates.mjs';
import { PasswordFile, STAFF_DOMAIN } from '../../tools/setup-business.mjs';
import { serve } from './server.mjs';

const { SUITE_SERVER, SUITE_PASSWORDS } = process.env;

export const isLive = Boolean(SUITE_SERVER && SUITE_PASSWORDS);
export const passwords = isLive ? new PasswordFile(SUITE_PASSWORDS) : null;
export const skipped = (what) => console.log(`skip ${what}: SUITE_SERVER and SUITE_PASSWORDS are not set`);

/** The client and the server under one address, the way the web server in deploy/ puts them. */
export async function oneAddress() {
  const files = await serve({ extra: { '/config.json': JSON.stringify({ baseUrl: '/', name: 'Example Inn', staffDomain: 'staff.invalid', parts: ['hotel'], offline: true }) } });
  const front = http.createServer((request, response) => {
    const to = request.url.startsWith('/api') ? SUITE_SERVER : files.url;
    const ask = http.request(new URL(request.url, to), { method: request.method, headers: { ...request.headers, host: new URL(to).host } }, (answer) => { response.writeHead(answer.statusCode, answer.headers); answer.pipe(response); });
    ask.on('error', () => { response.writeHead(502); response.end(); });
    request.pipe(ask);
  });
  await new Promise((done) => front.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${front.address().port}`, close: async () => { front.closeAllConnections(); front.close(); await files.close(); } };
}

export const signInAs = (name, password = () => passwords.for(name)) => async (page) => {
  page.setDefaultTimeout(30000);
  await page.getByLabel(/^(Name|Sign-in name|User name|Username)/).first().fill(name);
  await page.getByLabel(/^Password/).first().fill(password());
  await page.getByRole('button', { name: /^Sign in/ }).click();
  await page.locator('.rail').waitFor();
};

/** A supervisor with an open shift of their own, whose drawer nobody else may touch. taken() gives the payments that went into it. */
export async function supervisorAtWork() {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(`noel@${STAFF_DOMAIN}`, passwords.for('noel'));
  const me = (await store.list('staff')).find((p) => p.data.UserId === store.user.id);
  const mine = (await store.list('shift', { state: 'Open' })).find((s) => s.data.Cashier === me.id);
  const shift = mine?.id ?? (await run(store, openShift, { drawer: 'Office', openingCash: 500 }, { now: new Date(), businessDate: today(), user: store.user, id: randomUUID })).result.id;
  return { taken: () => store.list('payment', { where: { Shift: shift } }) };
}

/** Opens a shift unless one is open already. */
export async function shiftOpen({ go, main, box, button, sees }) {
  await go('#hotel-shift');
  await main.getByText(/Count the cash in the drawer|Payments in this shift/).first().waitFor();
  if (await button('Open the shift').count()) {
    await box('Pieces of 1000').fill('2');
    await box('Drawer').fill('Front desk');
    await button('Open the shift').click();
  }
  await sees('Payments in this shift');
}

/** A walk-in of one night in the first free room. Gives the room. */
export async function walkIn({ page, go, main, button }, name) {
  await go('#hotel-new');
  const free = main.getByRole('button', { name: /^\d{3}/, disabled: false }).first();
  const room = (await free.innerText()).match(/\d{3}/)[0];
  await free.click();
  await page.getByPlaceholder('Type a name or phone number').fill(name);
  await page.getByText('Add new guest').first().click();
  return room;
}

export async function charge({ page, dialog, button, box, closed }, what, price) {
  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill(what);
  await page.getByRole('option', { name: new RegExp(what) }).first().click();
  await box(/^Price/, dialog).fill(price);
  await button('Add to the bill', dialog).click();
  await closed();
}

/** Waits until the client and every list are on the device, so that it can go on without internet. */
export async function allOnDevice(page) {
  for (let i = 0; i < 90; i += 1) {
    if (await page.evaluate(async () => { const { listsState, offlineState } = await import('/shell/offline.mjs'); return listsState() === 'here' && offlineState() === 'kept'; })) return;
    await page.waitForTimeout(1000);
  }
  throw new Error('The lists did not all arrive on the device.');
}

/** The browser writes down every refused or lost request. Those a check asked for are looked at and taken out. */
export function meantToHappen(problems, words) {
  const given = problems.splice(0);
  assert.ok(given.length > 0, `Nothing was refused, though ${words} was expected.`);
  assert.deepEqual(given.filter((line) => !words.test(line)), []);
}

export async function agreedBy({ box, dialog }, name) {
  await box("Supervisor's sign-in name", dialog).fill(name);
  await box("Supervisor's password", dialog).fill(passwords.for(name));
}
