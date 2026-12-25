// The cashier of the practice hotel, from an unpaid account to an open shift and the first sale. Run: node tests/browser/cashier.spec.mjs
import assert from 'node:assert/strict';
import { check } from './hotel-browser.mjs';

await check('cashier', 'A cashier comes from an unpaid account to a shift of their own', async ({ page, go, box, button, sees, keep, main }) => {
  await go('#books-receivables');
  await main.getByText('Gregorio Tumulak').first().click({ timeout: 60000 });
  await button('Open a shift').click();
  await main.getByRole('heading', { level: 1 }).filter({ hasText: /shift/i }).waitFor();
  assert.equal(await page.getByText('is not open to your role').count(), 0);
  assert.equal(await page.getByText('You cannot open a shift yet').count(), 0);
  await box('Pieces of 1000').fill('2');
  await button('Open the shift').click();
  await main.getByRole('heading', { name: 'Sell' }).waitFor();
  await keep('sell');
  await page.keyboard.type('WATER');
  await page.keyboard.press('Enter');
  await main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem').first().waitFor();
  await page.keyboard.press('F9');
  await page.keyboard.type('50');
  await page.keyboard.press('Enter');
  await sees('Give change');
  await sees('15.00');
  // The way back to the shift must be on the menu, or nobody can close it.
  await go('#pos-shift');
  await button('Count and close the shift').waitFor();
  await keep('shift');
}, { role: 'Cashier', demo: true });
