// The first and the last entry of a year on a business with empty books: what it had at the start, then the year is closed.
// Run: node tests/browser/books-year.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

const today = () => new Date(Date.now() + 8 * 3600000).toISOString().slice(0, 10);
const year = String(Number(today().slice(0, 4)) - 1);

await check('books-year', 'opening balances are saved and a year is closed', async (at) => {
  const { go, button, box, sees, keep, page, dialog, main, closed, pick, text } = at;
  await sees('Opening balances');
  await box('Date').fill(`${year}-11-30`);
  await pick('Account, line 1', '1010');
  await box('Debit').fill('50000');
  await sees(/Goes to .* as a credit/);
  await keep('opening');
  await button('Save the opening balances').click();
  await page.getByText('Opening balances saved').first().waitFor();
  await go('#books-entry');
  await sees('Write a journal entry');
  await box('Date').fill(`${year}-12-15`);
  await box('What it is for').fill('Bank charges of the year');
  await pick('Account, line 1', 'Bank and card charges');
  await box('Debit').fill('750');
  await pick('Account, line 2', '1010');
  await button(/on line 2/).click();
  await button('Save the entry').click();
  await page.getByText('Entry saved: Bank charges of the year').first().waitFor();
  await go('#books-months');
  await button('Close a year').click();
  await box('Year', dialog).waitFor();
  await keep('close-year');
  await button(`Close the year ${year}`, dialog).click();
  await closed();
  await page.getByText(`The income and expenses of ${year} are closed`).first().waitFor();
  await button('Close a year').click();
  await button(`Close the year ${year}`, dialog).click();
  await page.getByText(/already closed/).first().waitFor();
  await page.keyboard.press('Escape');
  await closed();
  await go('#reports-balance-sheet');
  await sees('Total liabilities and equity');
  const sheet = await text();
  assert.match(sheet, /Retained earnings\s*-750\.00/i);
  assert.match(sheet, /Total assets\s*49,250\.00/i);
  assert.match(sheet, /Total liabilities and equity\s*49,250\.00/i);
  await keep('sheet');
  await go('#books-journal');
  await main.waitFor();
}, { business: 'sample', extra: sampleWith('await run(books.setUpChart, {});'), start: 'books-opening' });
