// Runs with plain node: node tests/browser/hotel-day2.spec.mjs
// A guest who leaves late on the next day, then a day's work on the practice hotel itself: a party, and a bill put on account over the limit.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

const at = (day, time) => new Date(`2027-03-${day}T${time}:00+08:00`);

const nextDay = async (hotel) => {
  const { page, button, box, go, sees } = hotel;
  await go('#hotel-shift');
  await button(/^Count and close/).click();
  await box('Pieces of 1000').fill('2');
  await box('Pieces of 100').fill('5');
  await button(/^Close the shift/).click();
  await sees('The cash was exact');

  await page.clock.setSystemTime(at('11', '15:20'));
  await page.reload();
  await openShift(hotel);
  await go('#hotel-desk');
};

await check('late', 'the late check-out is offered with its price', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  await page.clock.install({ time: at('10', '10:00') });
  await page.reload();
  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Pia Ramos');
  await page.getByText('Add new guest').first().click();
  await sees('1,120.00');
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Pia Ramos' }).waitFor();
  await nextDay(hotel);
  await main.getByRole('tab', { name: /^Leaving/ }).click();
  await button(/Pia Ramos/, main).click();
  await button(/^Check out/, main).click();
  await sees('Check-out was at 12:00. It is now 15:20.', dialog);
  await keep('offer');
  await button('Charge 560.00', dialog).click();
  await sees('PHP 1,680.00 is still to pay', dialog);
  assert.equal(await button('Charge 560.00', dialog).count(), 0, 'It is offered once.');
  await keep('charged');
  await button('Take payment', dialog).click();
  await button(/^Exact/, dialog).click();
  await button(/^Save the payment/, dialog).click();
  await closed();
  await button(/^Check out/, main).click();
  await button(/^Check out/, dialog).click();
  await closed();
  await sees('Checked out');
});

await check('late-free', 'leaving late after the only night was given free asks for a price', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  await page.clock.install({ time: at('10', '15:00') });
  await page.reload();
  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Pia Ramos');
  await page.getByText('Add new guest').first().click();
  await sees('1,120.00');
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Pia Ramos' }).waitFor();
  await main.getByRole('button', { name: /^Open Room/ }).click();
  await button('Void', dialog).click();
  await box('Why is it voided?', dialog).fill('A present');
  await button('Void the charge', dialog).click();
  await closed();
  await nextDay(hotel);
  await main.getByRole('tab', { name: /^Leaving/ }).click();
  await button(/Pia Ramos/, main).click();
  await button(/^Check out/, main).click();
  await sees('Check-out was at 12:00. It is now 15:20.', dialog);
  await sees('Room 101 has no price on this bill. Write the price for the late check-out.', dialog);
  await keep('no-price');
}, { role: 'Supervisor' });

await check('party', 'a party on the practice hotel, and a bill on account over the limit', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  const save = async (name) => { await button(name, dialog).click(); await closed(); };
  await go('#hotel-new');
  await main.getByRole('radio', { name: 'Coming later' }).check();
  const day = await page.evaluate(() => new Date(Date.now() + 40 * 86400000).toISOString().slice(0, 10));
  await box('Arrive').fill(day);
  await button(/^HALL/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Rey Magsaysay');
  await page.getByText('Add new guest').first().click();
  await box('Phone').fill('0917 555 0999');
  await box('Name of the event').fill('Sixtieth birthday');
  await sees('6,000.00');
  await button(/^Save booking/).click();
  await page.getByRole('heading', { name: 'Rey Magsaysay' }).waitFor();
  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('Reunion');
  await page.getByRole('option', { name: /Reunion lunch/ }).first().click();
  await box(/^Number of guests/, dialog).fill('60');
  await sees('28,500.00', dialog);
  await save('Add to the bill');
  await main.getByRole('button', { name: /^Open Reunion lunch$/ }).click();
  await button('Correct it', dialog).click();
  await box('Number of guests', dialog).fill('70');
  await box('Why is it corrected?', dialog).fill('Ten more are coming');
  await keep('guests');
  await save('Save the correction');
  const total = main.getByLabel('How the total is made up');
  await total.getByText('38,000.00', { exact: true }).last().waitFor();

  const customer = async () => {
    await go('#setup-customers');
    await box('Search').fill('Magsaysay');
    await main.getByRole('button', { name: /Rey Magsaysay/ }).first().click();
    await button('Change the details', dialog).click();
  };
  const workAs = async (role) => {
    await page.locator('.rail-foot button:visible, .top button:visible').last().click();
    await dialog.getByRole('radio', { name: role }).check();
    await page.keyboard.press('Escape');
    await closed();
  };
  await customer();
  assert.equal(await box('Credit limit', dialog).isDisabled(), true, 'The front desk does not set a credit limit.');
  await button('Cancel', dialog).click();
  await workAs(/Supervisor/);
  await customer();
  await box('Credit limit', dialog).fill('5000');
  await save('Save');
  await workAs(/Front desk/);
  await main.getByRole('button', { name: /Rey Magsaysay/ }).first().click();
  await sees('5,000.00', dialog);
  await dialog.getByRole('button', { name: /BK-/ }).first().click();
  await page.getByRole('heading', { name: 'Rey Magsaysay' }).waitFor();
  await button(/^Take payment/).click();
  await dialog.getByRole('radio', { name: /account|credit/i }).or(box('Paid by', dialog)).first().waitFor();
  const radio = dialog.getByRole('radio', { name: /account|credit/i });
  if (await radio.count()) await radio.first().check();
  else await box('Paid by', dialog).selectOption({ label: await box('Paid by', dialog).locator('option', { hasText: /account|credit/i }).first().innerText() });
  await button(/^Save the payment/, dialog).click();
  await sees(/over the credit limit/, dialog);
  await keep('over-limit');
  await box('Why may it go on account?', dialog).fill('Pays every month');
  await box('Approved by', dialog).selectOption({ index: 1 });
  await save(/^Save the payment/);
  await total.getByText('Left to pay').waitFor();
  assert.match(await text(total), /Left to pay 0.00/);
  await go('#setup-customers');
  await box('Search').fill('Magsaysay');
  await sees('38,000.00');
  await main.getByRole('button', { name: /Rey Magsaysay/ }).first().click();
  await button('Statement of account', dialog).click();
  await sees('38,000.00', dialog);
  await keep('statement');
}, { demo: true });
