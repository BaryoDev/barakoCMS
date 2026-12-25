// Runs with plain node: node tests/browser/hotel-walkin.spec.mjs
// A walk-in with one senior of two, from the first cash count to the daily report.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

await check('walkin', 'a walk-in from count to report', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  await sees('You have no open shift');
  await keep('desk-empty');

  await openShift(hotel);
  await keep('shift-open');

  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Maria Reyes');
  await page.getByText('Add new guest').first().click();
  assert.equal(await box('Last name').inputValue(), 'Reyes');
  await box('Adults').fill('2');
  await main.getByRole('radio', { name: 'Senior' }).check();
  await box('Senior citizen ID number').fill('SC-1234');
  await sees('960.00');
  await keep('new-booking');
  await button(/^Save and check in/).click();

  await page.getByRole('heading', { name: 'Maria Reyes' }).waitFor();
  await sees('960.00');
  await keep('bill');
  await button(/^Take payment/).click();
  await page.keyboard.press('Enter');
  await sees('Type the cash received, or press Exact.', dialog);
  assert.doesNotMatch(await dialog.getByText('Cash received', { exact: false }).first().innerText(), /optional/, 'the cash is needed, so the box does not say optional');
  await dialog.getByRole('button', { name: '1,000', exact: true }).click();
  await sees('Change PHP 40.00', dialog);
  await keep('pay');
  await button(/^Save the payment/, dialog).click();
  await closed();
  await button(/^Check out/, main).click();
  await sees('Nothing is left to pay', dialog);
  await keep('check-out');
  await button(/^Check out/, dialog).click();
  await closed();
  await sees('Checked out');
  await keep('bill-done');
  await button(/^Print bill/).click();
  await keep('print-ask');
  await button(/full page/, dialog).click();
  await dialog.getByText('Not an official receipt').first().waitFor();
  await keep('print');
  await page.keyboard.press('Escape');

  await go('#hotel-housekeeping');
  await button('Mark room 101 clean').waitFor();
  await keep('housekeeping');
  await button('Mark room 101 clean').click();
  await sees('Every room is clean');

  await go('#hotel-shift');
  await button(/^Count and close/).click();
  await box('Pieces of 1000').fill('3');
  await box('Pieces of 200').fill('2');
  await box('Pieces of 50').fill('1');
  await sees('Short by PHP 10.00');
  await box(/^Note/).fill('Ten pesos missing from the change.');
  await keep('shift-close');
  await button(/^Close the shift/).click();
  await sees('The cash was short by PHP 10.00');
  await keep('shift-closed');

  await go('#reports-hotel-day');
  await sees('Cash counted');
  const report = await text();
  for (const line of ['Cash at opening 2,500.00', 'Cash received 960.00', 'Cash that should be in the drawer 3,460.00', 'Cash counted 3,450.00', 'Short -10.00', 'Rooms occupied 1 of 4', 'Arrivals 1']) assert.ok(report.includes(line), `The daily report should say "${line}". It says: ${report}`);
  await keep('day');
  await button(/Money taken in/, main).click();
  await sees('Maria Reyes', dialog);
  await keep('day-entries');
  await button('Close', dialog).click();
  await button(/^Print/, main).click();
  await button('Full page', dialog).click();
  await sees('Not an official receipt', dialog);
  await keep('day-print');
});
