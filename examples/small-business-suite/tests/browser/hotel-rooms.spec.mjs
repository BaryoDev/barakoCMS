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

await check('cleaner', 'housekeeping sees the rooms and no money', async ({ page, main, dialog, keep, button, box, go, sees, closed }) => {
  await go('#hotel-housekeeping');
  await sees('Every room is clean');
  await button(/^All/, main).or(page.getByRole('tab', { name: /^All/ })).first().click();
  await button('Other conditions for room 201').click();
  await dialog.getByRole('radio', { name: 'Out of order' }).check();
  await box('Note', dialog).fill('Broken lamp');
  await button('Save', dialog).click();
  await closed();
  await page.getByRole('tab', { name: /^To clean/ }).click();
  await sees('Broken lamp');
  await keep('board');
  await button('Print the list').click();
  await dialog.getByText('Done by').waitFor();
  await keep('list');
  await page.keyboard.press('Escape');
  assert.equal(await page.getByRole('link', { name: 'New booking' }).count(), 0);
  await go('#hotel-shift');
  await page.waitForTimeout(300);
  assert.equal(await page.getByText('Open the shift').count(), 0, 'Housekeeping must not get the shift screen.');
}, { role: 'Housekeeping' });
