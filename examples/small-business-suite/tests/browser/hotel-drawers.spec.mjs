// Runs with plain node: node tests/browser/hotel-drawers.spec.mjs
// Cash goes into the drawer of whoever takes it, and an entry the server has not numbered yet says so.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

async function book({ page, go, button, main }, name, room) {
  await go('#hotel-new');
  await button(room, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill(name);
  await page.getByText('Add new guest').first().click();
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name }).waitFor();
}

const pay = async ({ button, dialog, closed }) => { await button(/^Exact/, dialog).click(); await button(/^Save the payment/, dialog).click(); await closed(); };

await check('drawers', 'money goes into the own drawer, or into one chosen by name', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  const workAs = async (role) => {
    await page.locator('.rail-foot button:visible, .top button:visible').last().click();
    await dialog.getByRole('radio', { name: role }).check();
    await page.keyboard.press('Escape');
    await closed();
  };
  const inShift = async (count) => {
    await go('#hotel-shift');
    await sees('Payments in this shift');
    const rows = main.getByRole('table', { name: 'Payments' }).locator('tbody tr');
    await page.waitForTimeout(500);
    assert.equal(await rows.count(), count);
  };

  await workAs(/Supervisor/);
  await go('#hotel-shift');
  await box('Pieces of 1000').fill('1');
  await box('Drawer').fill('Office');
  await button('Open the shift').click();
  await sees('Count and close the shift');

  await workAs(/Front desk/);
  await go('#hotel-desk');
  await sees('You have no open shift');
  assert.doesNotMatch(await text(), /drawer Office/, 'The shift of somebody else is not this one.');
  await book(hotel, 'Rosa Lim', /^101/);
  await sees('You have no open shift');
  assert.equal(await button(/^Take (payment|deposit)/, main).count(), 0, 'No money without an own shift.');
  assert.equal(await main.getByRole('button', { name: /^Check out/ }).count(), 1, 'One button for each thing.');
  await keep('no-own-shift');
  await openShift(hotel);
  await go('#hotel-bookings');
  await main.getByRole('button', { name: /Rosa Lim/ }).first().click();
  await button(/^Take payment/).click();
  assert.equal(await dialog.getByLabel(/which drawer/).count(), 0, 'A clerk has one drawer.');
  await box('Amount to pay', dialog).fill('300');
  await pay(hotel);
  await inShift(1);

  await workAs(/Supervisor/);
  await inShift(0);
  await go('#hotel-bookings');
  await main.getByRole('button', { name: /Rosa Lim/ }).first().click();
  await button(/^Take payment/).click();
  const drawer = dialog.getByLabel(/^Into which drawer/);
  assert.match(await drawer.locator('option:checked').innerText(), /^Office, your own/);
  await drawer.selectOption({ label: 'Front desk, Joy Castro' });
  await box('Amount to pay', dialog).fill('200');
  await keep('chosen-drawer');
  await pay(hotel);
  await inShift(0);

  await workAs(/Owner/);
  await go('#hotel-bookings');
  await main.getByRole('button', { name: /Rosa Lim/ }).first().click();
  await sees('You have no open shift');
  await keep('owner-chooses');
  await button('Front desk, Joy Castro').click();
  await button(/^Take payment/).click();
  assert.match(await drawer.locator('option:checked').innerText(), /^Front desk, Joy Castro/);
  await box('Amount to pay', dialog).fill('100');
  await pay(hotel);
  await workAs(/Front desk/);
  await inShift(3);
}, { role: 'Front desk' });

await check('unnumbered', 'an entry without a number yet says that it follows', async (hotel) => {
  const { page, main, dialog, keep, button, go, sees, closed, text, box } = hotel;
  // What a device without internet holds: everything but the number, which only the server gives.
  await page.evaluate(async () => {
    const { LocalStore } = await import('/engine/local-store.mjs');
    const bare = (entry) => { if (!entry?.data || !('Number' in entry.data)) return entry; const { Number: _, ...data } = entry.data; return { ...entry, data }; };
    const { get, list } = LocalStore.prototype;
    LocalStore.prototype.get = async function (...a) { return bare(await get.apply(this, a)); };
    LocalStore.prototype.list = async function (...a) { const found = await list.apply(this, a); return Object.assign(found.map(bare), { capped: found.capped, total: found.total }); };
  });
  const clean = async (where) => assert.doesNotMatch(await text(page.locator('body')), /undefined|null/, where);
  await openShift(hotel);
  await clean('shift');
  await book(hotel, 'Rosa Lim', /^101/);
  await sees(/New bill, number follows/);
  await clean('bill');
  await keep('new-bill');
  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('towel');
  await page.getByRole('option', { name: /Extra towel/ }).first().click();
  await button('Add to the bill', dialog).click();
  await closed();
  await clean('after a charge');
  await button(/^Take payment/).click();
  await pay(hotel);
  await clean('after a payment');
  await main.getByRole('table', { name: 'Payments' }).getByRole('button', { name: /^Open Number follows/ }).click();
  await sees('New payment, number follows', dialog);
  await page.keyboard.press('Escape');
  await closed();
  for (const what of ['Bill, full page', 'Bill, small roll', 'Registration card']) {
    await button('Print bill').click();
    await button(what, dialog).click();
    await page.locator('.sheet-holder [data-print]').getByText(/Number follows/).first().waitFor();
    await clean(what);
    await page.keyboard.press('Escape');
    await closed();
  }
  for (const hash of ['#hotel-desk', '#hotel-calendar', '#hotel-shift', '#hotel-bookings']) {
    await go(hash);
    await page.waitForTimeout(700);
    await clean(hash);
  }
  await box('Search').fill('number follows');
  await main.getByRole('button', { name: /Rosa Lim/ }).first().waitFor();
  await keep('found');
});
