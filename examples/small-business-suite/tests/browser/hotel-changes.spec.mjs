// Runs with plain node: node tests/browser/hotel-changes.spec.mjs
// Changes to a booking that is already made: rooms, prices, breakfast, moving a charge, opening a closed bill, and the small roll print.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

await check('changes', 'rooms, prices and breakfast changed on a booking', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const settles = (line) => main.getByLabel('How the total is made up').getByText(line, { exact: true }).first().waitFor();
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  const menu = async (name) => { await button('Rooms and nights').click(); await button(name, dialog).click(); };
  const agreed = () => box('Approved by', dialog).selectOption({ index: 1 });

  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await box('Leave').fill(await page.evaluate(() => { const d = new Date(Date.now() + 2 * 86400000 + 8 * 3600000); return d.toISOString().slice(0, 10); }));
  await page.getByPlaceholder('Type a name or phone number').fill('Lina Gomez');
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0102');
  await main.getByLabel('Use a different price').check();
  await box('Price a night').fill('1000');
  await box('Why is the price lower?').fill('Agreed by phone');
  await box('Approved by', main).selectOption({ index: 1 });
  await sees('2,000.00');
  await keep('own-price');
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Lina Gomez' }).waitFor();
  await settles('2,000.00');

  await menu('Add another room');
  await box('Room', dialog).selectOption({ label: '102, Standard, 1,120.00' });
  await sees('4,240.00', dialog);
  await keep('add-room');
  await save('Add the room');
  await settles('4,240.00');
  await sees(/Room 101, 102/);

  await menu('Change the price of a night');
  await box('Room', dialog).selectOption({ label: '102' });
  await dialog.getByRole('radio', { name: 'Type a price' }).check();
  await box('Price a night', dialog).fill('1500');
  await box('Why?', dialog).fill('Better view');
  await sees('5,000.00', dialog);
  assert.equal(await box('Approved by', dialog).count(), 0, 'A higher price needs nobody else.');
  await box('Price a night', dialog).fill('900');
  await sees('3,800.00', dialog);
  await agreed();
  await keep('night-price');
  await save('Save the price');
  await settles('3,800.00');

  await menu('Breakfast, extra beds');
  await box('Room', dialog).selectOption({ label: '101' });
  await box('Extra beds', dialog).fill('1');
  await box('Extra breakfasts', dialog).fill('1');
  await sees('5,000.00', dialog);
  await keep('extras');
  await save('Save the change');
  await settles('5,000.00');

  await menu('Take a room or a day off');
  await box('Room', dialog).selectOption({ label: '102' });
  await dialog.getByRole('radio', { name: 'Only some' }).check();
  await dialog.getByRole('checkbox').last().check();
  await box('Why?', dialog).fill('Friend leaves a day early');
  await sees('4,100.00', dialog);
  await keep('take-off');
  await save('Take it off');
  await settles('4,100.00');
  await keep('changed');
  await button(/^Print bill/).click();
  await button(/small roll/, dialog).click();
  await dialog.getByText('Not an official receipt').first().waitFor();
  await keep('roll');
  await page.keyboard.press('Escape');
});

await check('reopen', 'a room added from the calendar, a charge moved, and a bill opened again', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  const book = async (name, room) => {
    await go('#hotel-new');
    await main.getByText('No room chosen yet').waitFor();
    await button(new RegExp(`^${room}`), main).click();
    await page.getByPlaceholder('Type a name or phone number').fill(name);
    await page.getByText('Add new guest').first().click();
    await sees('1,120.00');
    await button(/^Save and check in/).click();
    await page.getByRole('heading', { name }).waitFor();
  };
  await openShift(hotel);
  await book('Omar Diaz', '101');
  await book('Rosa Lim', '102');

  await go('#hotel-calendar');
  const cell = page.locator('[data-cell="2-1"]');
  await cell.waitFor();
  await cell.focus();
  await page.keyboard.press('Enter');
  await button('Add to a booking', dialog).click();
  await dialog.getByPlaceholder(/^Type a name or booking/).fill('Rosa');
  await page.getByText('Rosa Lim').last().click();
  await keep('which-booking');
  await button('Go on', dialog).click();
  await sees('Charges after', dialog);
  await sees('3,360.00', dialog);
  await save('Add the room');
  await sees(/Room 102, 201/);

  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('towel');
  await page.getByText('Extra towel').first().click();
  await save('Add to the bill');
  await button(/Extra towel/, main).click();
  await button(/Move to another bill/, dialog).click();
  await box('To the bill of', dialog).fill('Omar');
  await page.getByText('Omar Diaz').last().click();
  await box('Why?', dialog).fill('He asked for it');
  await keep('transfer');
  await save(/^Move/);

  await button(/^Take payment/).click();
  await dialog.getByRole('radio', { name: 'Card' }).check();
  await box('Reference number', dialog).fill('7712');
  await save(/^Save the payment/);
  await button(/^Check out/, main).click();
  await save(/^Check out/);
  await sees('Checked out');
  await button('Reopen this bill').click();
  await box('Why is it reopened?', dialog).fill('Forgot the laundry');
  await keep('reopen');
  await save('Reopen the bill');
  await sees('In house');
  await keep('reopened');
}, { role: 'Supervisor' });

await check('dates', 'the dates of a booking changed before the guest is here, and rooms that stay longer', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  const settles = (line) => main.getByLabel('How the total is made up').getByText(line, { exact: true }).first().waitFor();
  const [today, next, third, fourth, fifth] = await page.evaluate(() => [0, 1, 2, 3, 4].map((n) => new Date(Date.now() + (8 + n * 24) * 3600000).toISOString().slice(0, 10)));
  await openShift(hotel);
  await go('#hotel-new');
  await main.getByRole('radio', { name: 'Coming later' }).check();
  await box('Leave').fill(third);
  await box('Arrive').fill(next);
  await button(/^101/, main).click();
  await button(/^102/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Dina Ferrer');
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0104');
  await sees('2,240.00');
  await button('Save booking, 2 rooms').click();
  await page.getByRole('heading', { name: 'Dina Ferrer' }).waitFor();

  await button(/^Check in/, main).click();
  await sees('Arriving early', dialog);
  await button('Change the dates', dialog).click();
  assert.equal(await box('Arrive', dialog).inputValue(), today);
  assert.equal(await box('Leave', dialog).inputValue(), third, 'who comes early still leaves on the day that was booked');
  await sees('1 night becomes 2.', dialog);
  await sees('4,480.00', dialog);
  await keep('move-all');
  await save('Save the new dates');
  await settles('4,480.00');

  await button('Change dates').click();
  await box('Arrive', dialog).fill(next);
  assert.equal(await box('Leave', dialog).inputValue(), fourth, 'opened from the bill, two nights stay two nights');
  assert.equal(await dialog.getByText(/nights? becomes?/).count(), 0);
  await box('Arrive', dialog).fill(today);
  await button('Save the new dates', dialog).click();
  await sees('These are the dates it already has.', dialog);
  assert.equal(await box('Approved by', dialog).count(), 0, 'Nobody has to agree before anything is changed.');
  await box('Which rooms?', dialog).selectOption({ label: 'Only room 102' });
  await box('Leave', dialog).fill(next);
  await sees('3,360.00', dialog);
  await keep('move-one');
  await save('Save the new dates');
  await settles('3,360.00');

  await button(/^Check in/, main).click();
  await save(/^Check in/);
  await button('Change dates').click();
  await sees('All 2 rooms: 101, 102', dialog);
  await dialog.getByRole('radio', { name: 'Only some' }).check();
  await box('They leave on', dialog).fill(fourth);
  await button('Save the new date', dialog).click();
  await sees('Tick at least one room.', dialog);
  await dialog.getByRole('checkbox', { name: /^Room 102, now until/ }).check();
  await sees('5,600.00', dialog);
  await keep('one-longer');
  await save('Save the new date');
  await settles('5,600.00');
  await button('Change dates').click();
  await box('They leave on', dialog).fill(fifth);
  await sees('8,960.00', dialog);
  await keep('all-longer');
  await save('Save the new date');
  await sees('Room 101, 102.', page.locator('body'));

  await go('#hotel-calendar');
  const cell = page.locator('[data-cell="2-1"]');
  await cell.focus();
  await page.keyboard.press('Enter');
  await button('Add to a booking', dialog).click();
  await dialog.getByPlaceholder(/^Type a name or booking/).fill('Dina');
  const [, month, date] = fifth.split('-').map(Number);
  const leaves = `${date} ${['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][month - 1]}`;
  await page.getByText(new RegExp(`in house until ${leaves}`)).first().waitFor();
  await keep('true-leaving-date');
});
