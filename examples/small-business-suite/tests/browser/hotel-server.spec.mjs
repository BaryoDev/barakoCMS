// The front desk on a running barakoCMS, signed in as somebody whose only role is Front desk. hotel-live.mjs says how to run it.
// Two guest rooms must be free. It leaves two bookings a run.
import assert from 'node:assert/strict';
import { check } from './hotel-browser.mjs';
import { agreedBy, charge, isLive, meantToHappen, oneAddress, shiftOpen, signInAs, skipped, walkIn } from './hotel-live.mjs';

if (!isLive) skipped('the front desk on a server');
else {
  const site = await oneAddress();
  await check('server', 'a walk-in, an approval and a check-out on a real server', async (hotel) => {
    const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
    const guest = `Desk${Date.now().toString(36)}`;
    const save = async (name) => { await button(name, dialog).click(); await closed(); };
    await keep('signed-in');
    assert.equal(await page.getByRole('link', { name: 'Staff' }).count(), 0, 'The front desk does not set up staff.');

    await shiftOpen(hotel);
    const room = await walkIn(hotel, `Tina ${guest}`);
    await main.getByRole('radio', { name: 'Senior' }).check();
    await box('Senior citizen ID number').fill('SC-77');
    await main.getByText('To pay').first().waitFor();
    const due = (await text()).match(/To pay (?:PHP )?([\d,]+\.\d\d)/)[1];
    await keep('new');
    await button(/^Save and check in/).click();
    await page.getByRole('heading', { name: `Tina ${guest}` }).waitFor();
    const total = main.getByLabel('How the total is made up');
    await total.getByText(due, { exact: true }).last().waitFor();

    await charge(hotel, 'Restaurant', '200');
    await main.getByRole('button', { name: /^Open Restaurant/ }).click();
    await button('Void', dialog).click();
    await box('Why is it voided?', dialog).fill('Wrong room');
    await box("Supervisor's sign-in name", dialog).fill('carla');
    await box("Supervisor's password", dialog).fill('Not-The-Password-1');
    await button('Void the charge', dialog).click();
    await sees('That name and password do not match.', dialog);
    meantToHappen(hotel.problems, /401/);
    await agreedBy(hotel, 'noel');
    await keep('approval');
    await save('Void the charge');
    await main.getByRole('button', { name: /^Open Restaurant/ }).waitFor({ state: 'detached' });
    assert.ok((await text(total)).includes(`Left to pay ${due}`), 'The voided charge is off the bill.');

    await button(/^Take payment/).click();
    await button(/^Exact/, dialog).click();
    await button(/^Save the payment/, dialog).click();
    await closed();
    await main.getByRole('table', { name: 'Payments' }).getByRole('button', { name: /^Open/ }).first().click();
    await button('Void', dialog).click();
    await box('Why is it voided?', dialog).fill('Counted twice');
    await agreedBy(hotel, 'noel');
    await save('Void it');
    await button(/^Take payment/).waitFor();
    await button(/^Take payment/).click();
    await button(/^Exact/, dialog).click();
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
  }, { site, signIn: signInAs('carla') });
  await site.close();
}
