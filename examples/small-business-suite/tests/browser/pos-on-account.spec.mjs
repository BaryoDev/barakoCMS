// Money on an account at the till, and the count at closing. Run: node tests/browser/pos-on-account.spec.mjs [part]
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const only = process.argv[2];
const run = (name, ...rest) => (!only || only === name ? check(`on-account-${name}`, ...rest) : null);
const GUEST = 'Tumulak';
const amountsIn = async (row) => (await row.innerText()).match(/-?[\d,]+\.\d\d/g) ?? [];

await run('collect', 'after collecting for a sale it says that the stay is still owed, and the charge and the money have their own names', async (shop) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text, width } = shop;
  await shop.scanBox.fill('Extra towel');
  await page.keyboard.press('Enter');
  await main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem').first().waitFor();
  await page.keyboard.press('F6');
  await box('Find a customer', dialog).fill(GUEST);
  await page.keyboard.press('Enter');
  await closed();
  await sees(/No credit limit yet/);
  const customer = button(/^Customer/, main);
  assert.ok(await customer.evaluate((one) => one.scrollWidth <= one.clientWidth), 'the word on the button runs out of it');
  await keep('customer');
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'Charge to account' }).check();
  await box('Approved by', dialog).selectOption({ index: 1 });
  await button('Finish the sale', dialog).click();
  await closed();
  await button('Open this sale').click();
  await button(/^Collect 75\.00/, main).click();
  await button(/^Exact/, dialog).click();
  await button('Save the payment', dialog).click();
  await closed();
  const said = page.getByText(/is still owed for stay of/).first();
  await said.waitFor();
  assert.equal(await page.getByText('Nothing is owed any more.').count(), 0);
  await keep('collected');
  await sees('Charged to account');
  await sees('Received on account');

  await go('#pos-shift');
  await sees('Payments in this shift');
  const row = (name) => main.locator('tbody tr').filter({ hasText: name }).first();
  await row('Received on account').waitFor();
  await keep('shift');
  assert.deepEqual([await amountsIn(row('Charged to account')), await amountsIn(row('Received on account'))], [['75.00'], ['75.00']]);
  const over = await main.locator('.table-scroll').evaluateAll((all) => all.map((one) => one.scrollWidth - one.clientWidth));
  assert.ok(over.length > 0);
  assert.ok(width < 700 || over.every((px) => px <= 1), `a table is cut off: ${over}`);

  await go('#reports-hotel-day');
  await sees('Money by kind');
  const kinds = await text(main.locator('table').filter({ has: page.locator('caption', { hasText: 'Money by kind' }) }));
  assert.match(kinds, /Charged to account/);
  assert.match(kinds, /Received on account/);
  await keep('hotel-day');
}, { business: 'hotel', role: 'Front desk' });

await run('closing', 'the count at closing compares the cheques too, and a difference in them needs a note', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  await scan('RIC-01');
  await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'Cheque' }).check();
  await box('Cheque number', dialog).fill('0042');
  await button('Finish the sale', dialog).click();
  await closed();
  await go('#pos-shift');
  await sees('Cash that should be there');
  const sums = main.getByLabel(/^Cash( and slips)?$/).first();
  const [, expected] = (await text(sums)).match(/Cash that should be there ([\d,.]+)/);
  const cash = Number(expected.replaceAll(',', ''));
  await button(/^Count and close/).click();
  await box('Pieces of 1', main).fill(String(Math.floor(cash)));
  const cents = Math.round((cash - Math.floor(cash)) * 100);
  if (cents) await box('Pieces of 0.01').fill(String(cents));
  for (const field of ['Card slips', 'E-wallet and bank transfers']) {
    const slot = main.getByLabel(field);
    if (await slot.count() > 0) await slot.fill((await slot.locator('xpath=ancestor::div[contains(@class,"field")]').innerText()).match(/ ([\d,]+\.\d\d)\./)[1]);
  }
  await box('Cheques', main).fill('0');
  const compared = main.getByLabel('Compare', { exact: true });
  await compared.getByText('Cheques that should be there').waitFor();
  assert.match(await text(compared), /Cheques counted 0\.00 Short -/);
  await sees(/^Cheques: short by PHP/);
  await keep('compare');
  await button('Close the shift', main).click();
  await sees('Write a short note about the difference, or count again.');
  await box(/^Note/, main).fill('Cheque not found');
  await button('Close the shift', main).click();
  await sees(/^The cheques are short by PHP/);
  await sees('Cheques: short');
  await keep('closed');
});
