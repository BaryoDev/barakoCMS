// Runs with plain node: node tests/browser/hotel-money.spec.mjs
// A deposit that is used, and a cheque that is missing when the shift is counted: the same story at closing, on the shift, on paper and in the reports.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

const has = (text, lines) => { for (const line of lines) assert.ok(text.includes(line), `"${line}" is not in: ${text}`); };

await check('money', 'a cheque that is short is seen everywhere', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Maria Reyes');
  await page.getByText('Add new guest').first().click();
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Maria Reyes' }).waitFor();
  // 1,120.00: a deposit of 500.00 in cash that is used at once, and 620.00 by cheque.
  await button(/^Take (a )?deposit/).click();
  await box('Deposit', dialog).fill('500');
  await box('Cash received', dialog).fill('500');
  await button(/^Save the deposit/, dialog).click();
  await closed();
  await button(/^Use (the )?deposit/).click();
  await button(/^Use 500/, dialog).click();
  await closed();
  await button(/^Take payment/).click();
  await dialog.getByRole('radio', { name: 'Cheque' }).check();
  await box('Cheque number', dialog).fill('0012');
  await button(/^Save the payment/, dialog).click();
  await closed();

  await go('#hotel-shift');
  await sees('Payments in this shift');
  has(await text(), ['Money in all 1,120.00', 'no money 500.00', 'Cheques: should be 620.00']);
  await keep('open');
  await button(/^Count and close/).click();
  await box('Pieces of 1000').fill('3');
  await box('Cheques').fill('600');
  await sees('Cheques: short by PHP 20.00');
  await button(/^Close the shift/).click();
  await sees('Write a short note about the difference, or count again.');
  await box(/^Note/).fill('One cheque was written wrong.');
  await keep('closing');
  await button(/^Close the shift/).click();
  await sees('The cheques are short by PHP 20.00');
  has(await text(), ['Cheques: should be 620.00', 'Cheques: counted 600.00', 'Cheques: short -20.00']);
  await keep('closed');
  await button('Print the shift report').click();
  await button('Full page', dialog).click();
  await sees('Not an official receipt', dialog);
  has(await text(dialog), ['Cheques: counted 600.00', 'Cheques: short -20.00', 'Money in all 1,120.00']);
  await keep('print');
  await page.keyboard.press('Escape');

  await go('#reports-shifts');
  await sees('Cheques short 20.00');
  await keep('shifts');
  await go('#reports-hotel-day');
  await sees('Cheques short 20.00');
  await sees('Paid without money');
  await keep('day');
  await go('#reports-guests');
  await sees('Maria Reyes');
  await main.getByRole('tab', { name: /^In house/ }).click();
  await keep('guests');
}, { role: 'Supervisor' });
