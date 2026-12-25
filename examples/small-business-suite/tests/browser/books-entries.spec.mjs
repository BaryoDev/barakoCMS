// The books by hand on the practice contractor: an entry, a voucher, a deposit, and a closed month that takes nothing.
// Run: node tests/browser/books-entries.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

const lastMonth = (today) => new Date(Date.UTC(Number(today.slice(0, 4)), Number(today.slice(5, 7)) - 1, 0)).toISOString().slice(0, 10);

async function writeEntry(at, { description, amount, date }) {
  const { go, box, button, sees, pick } = at;
  await go('#books-entry');
  await sees('Write a journal entry');
  if (date) await box('Date').fill(date);
  await box('What it is for').fill(description);
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill(amount);
  await pick('Account, line 2', 'Bank and card charges');
  await button('Save the entry').waitFor();
}

await check('books-entry', 'a manual entry must reach a zero difference', async (at) => {
  const { button, box, sees, text, keep, dialog, page, main, closed, because } = at;
  await writeEntry(at, { description: 'Bank interest', amount: '1000' });
  assert.match(await text(), /Difference PHP ?1,000\.00/);
  await button('Save the entry').click();
  await sees('Nothing is saved yet');
  await keep('entry-off');
  const nudge = button(/on line 2/);
  await nudge.click();
  await sees(/Difference/);
  assert.match(await text(), /Difference PHP ?0\.00/);
  await keep('entry-equal');
  await button('Save the entry').click();
  await page.getByText('Entry saved: Bank interest').waitFor();
  await button('Open the entry').click();
  await sees('Bank interest', dialog);
  await keep('entry-open');
  await button('Print', dialog).click();
  await sees('Checked by', dialog);
  await keep('entry-print');
  await page.keyboard.press('Escape');
  await button('Reverse it').click();
  await because('Practice only');
  await button('Post the reversal').click();
  await sees('This entry was reversed', dialog);
  await page.keyboard.press('Escape');
  await closed();
  await keep('journal');
  assert.match(await main.innerText(), /Reversed/);
});

await check('books-closed', 'a closed month refuses an entry until the owner reopens it', async (at) => {
  const { go, button, box, sees, keep, page, dialog, main, text, because } = at;
  const today = await page.evaluate(() => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila' }).format(new Date()));
  await go('#books-months');
  await sees('Months');
  // The practice contractor closes a month on the tenth of the next, so the last one may still be open.
  if (await button(/^Post th/, main).isVisible()) await button(/^Post th/, main).click();
  await page.waitForTimeout(500);
  const closing = main.getByRole('button', { name: /^Close (?!the year)/ });
  if (await closing.count()) {
    await closing.first().click();
    await dialog.getByRole('button', { name: /^Close/ }).last().click();
    await dialog.waitFor({ state: 'detached' });
  }
  await sees('No month is waiting to be closed');
  await keep('months');
  await writeEntry(at, { description: 'Late charge', amount: '250', date: lastMonth(today) });
  await button(/on line 2/).click();
  await button('Save the entry').click();
  await sees(/is closed/);
  assert.equal(await box('What it is for').inputValue(), 'Late charge');
  await keep('refused');
  await go('#books-months');
  await button(/^Reopen/).click();
  await because('A late bank charge');
  await button('Reopen the month').click();
  await dialog.waitFor({ state: 'detached' });
  await button(/^Close (?!the year)/, main).waitFor();
  await go('#books-entry');
  assert.equal(await box('What it is for').inputValue(), 'Late charge');
  await button('Save the entry').click();
  await page.getByText('Entry saved: Late charge').waitFor();
  assert.doesNotMatch(await text(), /things? to correct/);
});

await check('books-days', 'a month lists the days still to post before it is closed', async (at) => {
  const { go, button, box, sees, keep, page, dialog, main, because, pick } = at;
  const today = await page.evaluate(() => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila' }).format(new Date()));
  await go('#books-post');
  await main.getByText('Nothing new to post').first().waitFor();
  await button('Post the day', main).click();
  await page.getByText(/^Nothing new to post for/).waitFor();
  await keep('nothing-new');
  await go('#books-months');
  await sees('Months');
  await button(/^(Reopen|Close (?!a month|the year)|Post th)/, main).waitFor();
  if (await button(/^Reopen/, main).isVisible() && await main.getByText('No month is waiting to be closed').isVisible()) {
    await button(/^Reopen/, main).click();
    await because('A late cost');
    await button('Reopen the month').click();
    await dialog.waitFor({ state: 'detached' });
  }
  await go('#construction-costs');
  await box('Date of the cost').fill(lastMonth(today));
  await box('What').fill('Gravel, late delivery');
  await box('Price of one').fill('1500');
  await pick('Bought from', 'Mabini Hardware');
  await button('Post the cost').click();
  await page.getByText('Gravel, late delivery posted, PHP 1,500.00').waitFor();
  await go('#books-months');
  await sees(/not in the books yet/);
  await keep('days-left');
  await button(/^Post th/, main).click();
  await sees(/^Every day of .* is in the books$/);
  await keep('ready-to-close');
  await button(/^Close (?!a month|the year)/, main).click();
  await dialog.getByRole('button', { name: /^Close [A-Z]/ }).click();
  await sees('No month is waiting to be closed');
});

await check('books-voucher', 'money paid out and money brought to the bank', async (at) => {
  const { go, button, box, sees, keep, page, dialog, pick, closed, main, because } = at;
  await go('#books-voucher');
  await box('Paid to').fill('Dao Office Supply');
  await box('What for').fill('Bond paper and ink');
  await pick('Kind of cost', '6050 Supplies');
  await box('Amount').fill('1000');
  await box('VAT you can claim').fill('120');
  await keep('voucher-form');
  await button('Pay PHP 1,120.00').click();
  await sees('Dao Office Supply', dialog);
  await keep('voucher');
  await button('Print', dialog).click();
  await sees('Received by', dialog);
  await keep('voucher-print');
  await page.keyboard.press('Escape');
  await button('Void it').click();
  await because('Written twice');
  await button('Void the voucher').click();
  await sees('This voucher is void', dialog);
  await page.keyboard.press('Escape');
  await closed();
  await go('#books-deposits');
  await button('Deposit to the bank').click();
  await box('Amount', dialog).fill('5000');
  await box('Bank', dialog).fill('Sample Bank');
  await keep('deposit-form');
  await button('Save the deposit').click();
  await closed();
  await sees('30,000.00');
  await main.getByText('5,000.00', { exact: true }).first().waitFor();
  await keep('deposits');
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await button('Void it', dialog).click();
  await because('Counted twice');
  await button('Void the deposit').click();
  await page.getByText(/is void$/).last().waitFor();
  await closed();
  await main.getByText('void', { exact: true }).first().or(main.getByText('Void', { exact: true }).first()).first().waitFor();
  await sees('35,000.00');
  await keep('deposit-void');
});
