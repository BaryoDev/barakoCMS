// The front desk on a running barakoCMS, signed in as somebody whose only role is Front desk. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5005 SUITE_USER=carla SUITE_PASSWORD=... node tests/browser/hotel-server.spec.mjs
// The server is prepared with tools/setup-business.mjs, and two of its guest rooms must be free. It leaves two bookings a run.
import assert from 'node:assert/strict';
import http from 'node:http';
import { check } from './hotel-browser.mjs';
import { serve } from './server.mjs';

const { SUITE_SERVER, SUITE_USER, SUITE_PASSWORD } = process.env;

/** The client and the server under one address, the way the web server in deploy/ puts them. */
async function oneAddress() {
  const files = await serve({ extra: { '/config.json': JSON.stringify({ baseUrl: '/', name: 'Example Inn', staffDomain: 'staff.invalid', parts: ['hotel'] }) } });
  const front = http.createServer((request, response) => {
    const to = request.url.startsWith('/api') ? SUITE_SERVER : files.url;
    const ask = http.request(new URL(request.url, to), { method: request.method, headers: { ...request.headers, host: new URL(to).host } }, (answer) => { response.writeHead(answer.statusCode, answer.headers); answer.pipe(response); });
    ask.on('error', () => { response.writeHead(502); response.end(); });
    request.pipe(ask);
  });
  await new Promise((done) => front.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${front.address().port}`, close: async () => { front.closeAllConnections(); front.close(); await files.close(); } };
}

if (!SUITE_SERVER) console.log('skip the front desk on a server: SUITE_SERVER is not set');
else {
  const site = await oneAddress();
  await check('server', 'a walk-in, an approval and a check-out on a real server', async (hotel) => {
    const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
    const guest = `Desk${Date.now().toString(36)}`;
    const save = async (name) => { await button(name, dialog).click(); await closed(); };
    await keep('signed-in');
    assert.equal(await page.getByRole('link', { name: 'Staff' }).count(), 0, 'The front desk does not set up staff.');

    await go('#hotel-shift');
    await main.getByText(/Count the cash in the drawer|Payments in this shift/).first().waitFor();
    if (await button('Open the shift').count()) {
      await box('Pieces of 1000').fill('2');
      await box('Drawer').fill('Front desk');
      await button('Open the shift').click();
    }
    await sees('Payments in this shift');

    await go('#hotel-new');
    const free = main.getByRole('button', { name: /^\d{3}/, disabled: false }).first();
    const room = (await free.innerText()).match(/\d{3}/)[0];
    await free.click();
    await page.getByPlaceholder('Type a name or phone number').fill(`Tina ${guest}`);
    await page.getByText('Add new guest').first().click();
    await main.getByRole('radio', { name: 'Senior' }).check();
    await box('Senior citizen ID number').fill('SC-77');
    await main.getByText('To pay').first().waitFor();
    const due = (await text()).match(/To pay (?:PHP )?([\d,]+\.\d\d)/)[1];
    await keep('new');
    await button(/^Save and check in/).click();
    await page.getByRole('heading', { name: `Tina ${guest}` }).waitFor();
    const total = main.getByLabel('How the total is made up');
    await total.getByText(due, { exact: true }).last().waitFor();

    await button(/^Add charge/).click();
    await dialog.getByRole('radio', { name: /Restaurant/ }).or(dialog.getByPlaceholder(/^Laundry/)).first().waitFor();
    await dialog.getByPlaceholder(/^Laundry/).fill('Restaurant');
    await page.getByRole('option', { name: /Restaurant/ }).first().click();
    await box(/^Price/, dialog).fill('200');
    await save('Add to the bill');
    await main.getByRole('button', { name: /^Open Restaurant/ }).click();
    await button('Void', dialog).click();
    await box('Why is it voided?', dialog).fill('Wrong room');
    await box('Approved by', dialog).selectOption({ label: 'Noel Baguio' });
    await keep('approval');
    await save('Void the charge');
    await main.getByRole('button', { name: /^Open Restaurant/ }).waitFor({ state: 'detached' });
    assert.ok((await text(total)).includes(`Left to pay ${due}`), 'The voided charge is off the bill.');

    await button(/^Take payment/).click();
    await button(/^Save the payment/, dialog).click();
    await closed();
    await button(/^Check out/, main).click();
    await save(/^Check out/);
    await sees('Checked out');
    await keep('done');

    await go('#hotel-housekeeping');
    await button(`Mark room ${room} clean`).click();
    await sees(`Room ${room} is marked clean`);
    await go('#hotel-bookings');
    await box('Search').fill(guest);
    await sees(/^1 booking$/);
    await go('#setup-customers');
    await box('Search').fill(guest);
    await main.getByRole('button', { name: new RegExp(`Tina ${guest}`) }).first().click();
    await sees('1 booking', dialog);
    await keep('customer');
  }, {
    site,
    signIn: async (page) => {
      page.setDefaultTimeout(30000);
      await page.getByLabel(/^(Name|Sign-in name|User name|Username)/).first().fill(SUITE_USER);
      await page.getByLabel(/^Password/).first().fill(SUITE_PASSWORD);
      await page.getByRole('button', { name: /^Sign in/ }).click();
      await page.getByRole('heading', { name: 'Front desk' }).waitFor({ timeout: 30000 });
    },
  });
  await site.close();
}
