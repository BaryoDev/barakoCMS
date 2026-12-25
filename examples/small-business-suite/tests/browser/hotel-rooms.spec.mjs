// Runs with plain node: node tests/browser/hotel-rooms.spec.mjs
// Closing a room, a booking that is cancelled, one that never came, and what each role may open.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

async function reserve({ button, main, page, box, sees }, name, room) {
  await main.getByRole('radio', { name: 'Coming later' }).check();
  await button(new RegExp(`^${room}`), main).click();
  await page.getByPlaceholder('Type a name or phone number').fill(name);
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0101');
  await sees('To pay');
  await button(/^Save booking/).click();
  await sees(/^Bill BK-/);
}

await check('rooms', 'closing a room, cancelling and not arriving', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  await openShift(hotel);

  await go('#hotel-calendar');
  await button('Close a room').click();
  await box('Room', dialog).selectOption({ label: '202, Deluxe' });
  await box('Reason', dialog).fill('Aircon repair');
  await keep('close-room');
  await button('Close the room', dialog).click();
  await closed();
  await page.getByText('Closed: Aircon repair').first().click();
  await sees('Room 202 is closed', dialog);
  await button('Open the room again', dialog).click();
  await closed();
  await page.getByText('Closed: Aircon repair').waitFor({ state: 'detached' });

  await go('#hotel-new');
  await reserve(hotel, 'Ana Cruz', '101');
  await button('Cancel booking').click();
  await button('Cancel the booking', dialog).click();
  await sees(/correct/, dialog);
  await box('Why is it cancelled?', dialog).fill('Guest changed plans');
  await keep('cancel');
  await button('Cancel the booking', dialog).click();
  await closed();
  await sees('Why this booking ended');
  await keep('cancelled');

  await go('#hotel-new');
  await main.getByText('No room chosen yet').waitFor();
  await reserve(hotel, 'Leo Santos', '101');
  await button('No show').click();
  await box('What happened?', dialog).fill('Did not arrive');
  await button('Mark as no show', dialog).click();
  await closed();
  await go('#hotel-desk');
  await sees('Nobody else is expected today');
  assert.match(await text(), /Open bookings ?0/, 'No booking should be left open.');
  await keep('desk');
});

await check('pick', 'a pick on the calendar is used once, and the guest typed stays', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees } = hotel;
  const pick = async (row) => {
    await go('#hotel-calendar');
    const cell = page.locator(`[data-cell="${row}-2"]`);
    await cell.focus();
    await page.keyboard.press('Enter');
    await button('New booking', dialog).click();
  };
  await pick(0);
  await main.getByText(/^Room 101, 1 night/).waitFor();
  await go('#hotel-desk');
  await sees('Still to arrive');
  await go('#hotel-new');
  await main.getByText('No room chosen yet').waitFor();

  await pick(0);
  await main.getByText(/^Room 101, 1 night/).waitFor();
  await page.getByPlaceholder('Type a name or phone number').fill('Nena Ocampo');
  await page.getByText('Add new guest').first().click();
  await go('#hotel-desk');
  await sees('Still to arrive');
  await go('#hotel-new');
  await sees(/You had not saved this yet/);
  assert.equal(await box('Last name').inputValue(), 'Ocampo', 'The name typed is still there.');
  await main.getByText(/^Room 101, 1 night/).waitFor();
  await keep('kept');

  await pick(1);
  await main.getByText(/^Room 102, 1 night/).waitFor();
  assert.equal(await box('Last name').inputValue(), 'Ocampo');
  assert.equal(await main.getByRole('button', { name: /^10/, pressed: true }).count(), 1, 'Only the room picked last is booked.');
  await button(/^201/, main).click();
  await button('Save booking, 2 rooms').waitFor();
  await keep('two-rooms');
});

await check('years', 'the calendar goes to a day, and says the year when it is another one', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees } = hotel;
  const year = await page.evaluate(() => new Date().getFullYear() + 2);
  await go('#hotel-calendar');
  await box('Go to a day').fill(`${year}-03-05`);
  await sees(`5 Mar ${year} to 18 Mar ${year}`);
  const cell = page.locator('[data-cell="0-0"]');
  await cell.focus();
  await page.keyboard.press('Enter');
  await sees(`5 Mar to 6 Mar ${year}, 1 night`, dialog);
  await keep('another-year');
  await button('New booking', dialog).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Nena Ocampo');
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0103');
  await sees('To pay');
  await button(/^Save booking/).click();
  await sees(new RegExp(`^Bill BK-.*5 Mar to 6 Mar ${year}, 1 night`));
  await keep('bill-other-year');

  await go('#hotel-new');
  await main.getByText('No room chosen yet').waitFor();
  await page.getByPlaceholder('Type a name or phone number').fill('Nena  ocampo');
  await page.getByText('Add new guest').first().click();
  await sees('Nena Ocampo is already on the list');
  await keep('same-name');
  await button(/^Nena Ocampo, 0917/, main).click();
  assert.equal(await box('Last name').count(), 0, 'The entry on the list is used.');
  await go('#setup-customers');
  await button('Add customer').click();
  await box('First name', dialog).fill('Nena');
  await box('Last name', dialog).fill('Ocampo');
  const notice = dialog.getByText('Nena Ocampo is already on the list');
  await notice.waitFor();
  const [below, next] = [await notice.boundingBox(), await box('Company', dialog).boundingBox()];
  assert.ok(below.y < next.y, 'The warning stands right below the name.');
  await keep('same-name-customer');
});

await check('cleaner', 'housekeeping sees the rooms and no money', async ({ page, main, dialog, keep, button, box, go, sees, closed }) => {
  await go('#hotel-housekeeping');
  await sees('Every room is clean');
  await button(/^All/, main).or(page.getByRole('tab', { name: /^All/ })).first().click();
  await button('Other conditions for room 201').click();
  await dialog.getByRole('radio', { name: 'Out of order' }).check();
  await box('Note', dialog).fill('Broken lamp');
  await button('Save', dialog).click();
  await closed();
  await button('Other conditions for room 102').click();
  await dialog.getByRole('radio', { name: 'To clean' }).check();
  await button('Save', dialog).click();
  await closed();
  await page.getByRole('tab', { name: /^Out of order/ }).click();
  await sees('Broken lamp');
  await keep('board');
  await page.getByRole('tab', { name: /^To clean/ }).click();
  await sees('Mark clean');
  const paper = async () => {
    await button(/^Print/, main).click();
    await dialog.getByText('Done by').waitFor();
    return (await dialog.locator('.sheet-table').first().locator('tbody tr').allInnerTexts()).filter((row) => /^(101|102|201|202|Hall)\b/.test(row.trim()));
  };
  const toClean = await paper();
  assert.equal(toClean.length, 1, 'Only the room that needs work is on paper.');
  assert.match(toClean[0], /102/);
  await keep('list');
  await page.keyboard.press('Escape');
  await page.getByRole('tab', { name: /^All/ }).click();
  assert.equal((await paper()).length, 5, 'The other tab prints what it shows.');
  await sees('All rooms: 5 rooms.', dialog);
  await page.keyboard.press('Escape');
  assert.equal(await page.getByRole('link', { name: 'New booking' }).count(), 0);
  await go('#hotel-shift');
  await page.waitForTimeout(300);
  assert.equal(await page.getByText('Open the shift').count(), 0, 'Housekeeping must not get the shift screen.');
}, { role: 'Housekeeping' });
