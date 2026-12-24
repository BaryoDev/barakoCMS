// The list of accounts, the funds and the balance sheet on the practice contractor. Run: node tests/browser/books-accounts.spec.mjs
import { check } from './construction-browser.mjs';

await check('books-accounts', 'an account and a fund are added and used', async (at) => {
  const { go, button, box, sees, keep, page, dialog, closed, main, pick } = at;
  await go('#books-accounts');
  await sees('Cash on hand');
  await button('Add an account').click();
  await box('Number').fill('6055');
  await box('Name').fill('Safety gear');
  await keep('account');
  await button('Add the account').click();
  await closed();
  await box('Search').fill('safety');
  await main.getByText('6055').first().click();
  await box('Name').fill('Safety gear and signs');
  await button('Save', dialog).click();
  await closed();
  await sees('Safety gear and signs');
  await page.getByRole('tab', { name: /Funds/ }).click();
  await button('Add a fund').first().click();
  await box('Short code').fill('ROOF');
  await box('Name').fill('Chapel roof');
  await dialog.getByRole('radio', { name: /^Restricted/ }).check();
  await button('Add the fund').click();
  await closed();
  await sees('Chapel roof');
  await go('#books-voucher');
  await box('Paid to').fill('Dao Safety Shop');
  await box('What for').fill('Helmets');
  await pick('Kind of cost', 'Safety gear');
  await box('Amount').fill('800');
  await box('Fund').selectOption({ label: await box('Fund').locator('option', { hasText: 'Chapel roof' }).innerText() });
  await button('Pay PHP 800.00').click();
  await sees('Safety gear and signs', dialog);
  await go('#reports-funds');
  await sees('Chapel roof');
  await sees('800.00');
  await keep('funds');
}, { start: 'books-accounts' });

await check('books-balances', 'opening balances refuse an empty form, and the balance sheet prints', async (at) => {
  const { go, button, sees, keep, dialog, box } = at;
  await go('#books-opening');
  await sees('Opening balances');
  await button('Save the opening balances').click();
  await sees('Write at least one line.');
  await box('Date').waitFor();
  await go('#reports-balance-sheet');
  await sees('Total liabilities and equity');
  await button('Print').click();
  await sees('Total liabilities and equity', dialog);
  await keep('balance-sheet-print');
});
