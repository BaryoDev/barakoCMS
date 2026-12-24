// Runs with plain node: node tests/browser/hotel-bill.spec.mjs
// One booking picked on the calendar, then everything that can happen to its bill until the guest leaves early.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

await check('bill', 'a booking from the calendar, changed and settled', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  const says = async (...lines) => { const all = await text(main.getByLabel('How the total is made up')); for (const line of lines) assert.ok(all.includes(line), `The bill should say "${line}". It says: ${all}`); };
  const settles = (line) => main.getByLabel('How the total is made up').getByText(line, { exact: true }).first().waitFor();
  const save = async (name) => { await button(name, dialog).click(); await closed(); };

  await openShift(hotel);
  await go('#hotel-calendar');
  const today = page.locator('[data-cell="0-1"]');
  await today.waitFor();
  await today.focus();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Shift+ArrowRight');
  await keep('calendar');
  await page.keyboard.press('Enter');
  await sees('Room 102', dialog);
  await keep('picked');
  await button('New booking', dialog).click();
  await main.getByRole('radio', { name: 'Coming later' }).check();
  await page.getByPlaceholder('Type a name or phone number').fill('Reyes, Ben');
  await page.getByText('Add new guest').first().click();
  assert.equal(await box('First name').inputValue(), 'Ben');
  await box('Deposit now').fill('500');
  await box('Paid by').selectOption({ label: 'Cash' });
  await sees('2,240.00');
  await keep('booking');
  await button(/^Save booking/).click();

  await page.getByRole('heading', { name: 'Ben Reyes' }).waitFor();
  await says('Left to pay 2,240.00');
  await keep('reserved');
  await button(/^Check in/, main).click();
  await box('ID shown', dialog).fill('Passport P123');
  await save(/^Check in/);

  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('towel');
  await page.getByText('Extra towel').first().click();
  await box('How many', dialog).fill('2');
  await sees('100.00', dialog);
  await keep('charge');
  await save('Add to the bill');
  await settles('2,340.00');
  await button(/Extra towel/, main).click();
  await button('Correct it', dialog).click();
  await box('How many', dialog).fill('1');
  await box('Why is it corrected?', dialog).fill('Only one was given');
  await save('Save the correction');
  await settles('2,290.00');
  await button(/Extra towel/, main).click();
  await button('Void', dialog).click();
  await page.getByLabel('Why is it voided?').fill('Given back unused');
  await button('Void the charge').click();
  await closed();
  await settles('2,240.00');
  await button(/voided charges/, main).click();
  await keep('voided');

  await button('Change dates').click();
  await button('Day after', dialog).click();
  await sees('3,360.00', dialog);
  await keep('dates');
  await save('Save the new date');
  await settles('3,360.00');
  await button('Move room').click();
  await box('Move into room', dialog).selectOption({ index: 2 });
  await sees('Charges after', dialog);
  await keep('move');
  await save('Move the guest');
  await sees(/Room 201/);

  await button('Give discount').click();
  await dialog.getByRole('radio', { name: 'Other' }).check();
  await box('Percent off', dialog).fill('10');
  await box('Reason', dialog).fill('Opening promo');
  await sees('3,024.00', dialog);
  await keep('discount');
  await save('Save the discount');
  await settles('3,024.00');

  await button('Use the deposit').click();
  await save(/^Use 500/);
  await settles('2,524.00');
  await button(/^Take payment/).click();
  await dialog.getByRole('radio', { name: 'Card' }).check();
  await button(/^Save the payment/, dialog).click();
  await sees('Type the reference number.', dialog);
  await box('Reference number', dialog).fill('8841');
  await save(/^Save the payment/);
  await says('Left to pay 0.00');

  await button(/^Check out/, main).click();
  await sees('Leaving early', dialog);
  await button('Change the leaving date', dialog).click();
  await sees('1,008.00', dialog);
  await save('Save the new date');
  await settles('To give back');
  await keep('give-back');
  await button(/^Give back 2,016/).click();
  await box('Why?', dialog).fill('Two nights not used');
  await keep('refund');
  await save('Give the money back');
  await says('Left to pay 0.00');
  await button(/^Check out/, main).click();
  await save(/^Check out/);
  await sees('Checked out');
  await keep('done');
});
