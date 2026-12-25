// Runs with plain node: node tests/browser/hotel-move.spec.mjs
// A stay and a party that go to other dates with everything that belongs to them, and discounts that say what they cover.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

const at = (day, time) => new Date(`2027-03-${day}T${time}:00+08:00`);

async function start(hotel, day = '10') {
  await hotel.page.clock.install({ time: at(day, '10:00') });
  await hotel.page.reload();
  await openShift(hotel);
}

async function book({ page, main, button, box, go }, { room, name, from, to, event }) {
  await go('#hotel-new');
  await main.getByRole('radio', { name: 'Coming later' }).check();
  await box('Leave').fill(to);
  await box('Arrive').fill(from);
  await button(room, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill(name);
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0166');
  if (event) await box('Name of the event').fill(event);
  await button(/^Save booking/).click();
  await page.getByRole('heading', { name }).waitFor();
}

await check('move', 'what belongs to one night stays with it when the stay moves', async (hotel) => {
  const { main, dialog, keep, button, box, sees, closed, text } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  await start(hotel);
  await book(hotel, { room: /^101/, name: 'Lina Reyes', from: '2027-03-20', to: '2027-03-23' });
  await button('Rooms and nights').click();
  await button(/^Breakfast, extra beds/, dialog).click();
  await dialog.getByRole('radio', { name: 'Only some' }).check();
  await dialog.getByRole('checkbox').first().check();
  await box('Extra beds', dialog).fill('2');
  await save('Save the change');
  await sees('Extra bed, room 101');

  await button('Change dates').click();
  await box('Arrive', dialog).fill('2027-03-21');
  assert.equal(await box('Leave', dialog).inputValue(), '2027-03-24', 'three nights stay three nights');
  const moves = dialog.getByRole('list', { name: 'What changes' });
  await moves.getByText('Extra bed, room 101, night 1').waitFor();
  assert.match(await text(moves), /night 1 .*800\.00/);
  await moves.getByText('Was 20 Mar, now 21 Mar. Goes along.').first().waitFor();
  await sees('4,160.00', dialog);
  await keep('one-day-later');
  await box('Leave', dialog).fill('2027-03-25');
  await moves.getByText('New night, at the usual price of the list.').waitFor();
  await sees('5,280.00', dialog);
  await keep('one-night-more');
  await box('Arrive', dialog).fill('2027-03-22');
  assert.equal(await box('Leave', dialog).inputValue(), '2027-03-25', 'a leaving date set by hand stays');
  await box('Arrive', dialog).fill('2027-03-21');
  await box('Leave', dialog).fill('2027-03-24');
  await sees('4,160.00', dialog);
  await save('Save the new dates');
  await main.getByLabel('How the total is made up').getByText('4,160.00', { exact: true }).last().waitFor();

  await button('Change dates').click();
  await box('Leave', dialog).fill('2027-03-22');
  await moves.getByText('This night is no longer booked, so it comes off the bill.').first().waitFor();
  await keep('shorter');
  await button('Cancel', dialog).click();
  await closed();
});

await check('move-price', 'the price agreed before, or the price of the list', async (hotel) => {
  const { main, dialog, keep, button, box, sees, closed } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  await start(hotel);
  await book(hotel, { room: /^101/, name: 'Omar Diaz', from: '2027-03-20', to: '2027-03-22' });
  await button('Rooms and nights').click();
  await button(/^Change the price/, dialog).click();
  await dialog.getByRole('radio', { name: 'Type a price' }).check();
  await box(/^Price/, dialog).fill('900');
  await box('Why?', dialog).fill('Returning guest');
  await keep('agreed-price');
  await save(/^Save/);
  await main.getByLabel('How the total is made up').getByText('1,800.00', { exact: true }).last().waitFor();
  await button('Change dates').click();
  await box('Arrive', dialog).fill('2027-03-21');
  await sees('1,800.00', dialog);
  await dialog.getByRole('radio', { name: 'From the price list' }).check();
  await dialog.getByText('Price of the list of today.').first().waitFor();
  await sees('2,240.00', dialog);
  await keep('from-the-list');
  await button('Cancel', dialog).click();
  await closed();
  await hotel.go('#reports-hotel-day');
  const cheaper = main.locator('table').filter({ has: hotel.page.locator('caption', { hasText: 'Cheaper than usual' }) });
  await cheaper.waitFor();
  assert.match(await hotel.text(cheaper), /900\.00 .*1,120\.00 .*440\.00 .*Mark Rivera/);
  const cut = await cheaper.evaluate((el) => el.scrollWidth - el.parentElement.clientWidth);
  assert.ok(cut <= 1, `who approved it is cut off by ${cut} px`);
  await keep('cheaper-than-usual');
}, { role: 'Supervisor' });

await check('move-event', 'the charges of an event go with it', async (hotel) => {
  const { dialog, keep, button, box, sees, closed, page } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  await start(hotel);
  await book(hotel, { room: /^Hall/, name: 'Rita Santos', from: '2027-03-20', to: '2027-03-22', event: 'Reunion' });
  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('Extra towel');
  await page.getByRole('option', { name: /Extra towel/ }).first().click();
  await box(/^Quantity|^How many/, dialog).fill('10');
  await save('Add to the bill');
  await button('Change dates').click();
  await box('Arrive', dialog).fill('2027-03-25');
  await dialog.getByRole('list', { name: 'What changes' }).getByText('Was 20 Mar, now 25 Mar. Goes along.').first().waitFor();
  await sees(/^Extra towel/, dialog);
  await keep('with-its-charges');
  await save('Save the new dates');
  await button('Give discount').click();
  await dialog.getByRole('radio', { name: 'Senior' }).check();
  await sees('No senior discount: the item is marked that way in Setup.', dialog);
  await sees('No senior discount: agreed as one price for a group.', dialog);
  assert.equal(await dialog.getByRole('checkbox', { name: /^Extra towel/ }).isDisabled(), true);
  await keep('no-discount-for-these');
  await button('Cancel', dialog).click();
  await closed();
});

await check('both-ways', 'a percent and an amount in one discount', async (hotel) => {
  const { main, dialog, keep, button, box, sees, closed } = hotel;
  await start(hotel);
  await book(hotel, { room: /^101/, name: 'Bert Luna', from: '2027-03-20', to: '2027-03-22' });
  await button('Give discount').click();
  await dialog.getByRole('radio', { name: 'Other' }).check();
  await box('Kind of discount', dialog).selectOption({ label: 'Agreed with the guest' });
  await button('Save the discount', dialog).click();
  await sees('Fill in the percent, the amount, or both.', dialog);
  await box('Percent off', dialog).fill('10');
  await box('Amount off each charge', dialog).fill('100');
  // Twice 1,120.00 less 112.00 less 100.00
  await sees('1,816.00', dialog);
  await box('Reason', dialog).fill('Regular guest');
  await keep('percent-and-amount');
  await button('Save the discount', dialog).click();
  await closed();
  await main.getByLabel('How the total is made up').getByText('1,816.00', { exact: true }).last().waitFor();
}, { role: 'Supervisor' });
