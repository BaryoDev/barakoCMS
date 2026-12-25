// Money of the books goes into, or comes out of, the drawer of whoever is signed in, or one an owner or supervisor chose by name.
// Run: node tests/browser/books-drawers.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

const THEIRS = 'Store, Joy Salcedo';

const workAs = async ({ page, dialog, closed }, role) => {
  await page.locator('.rail-foot button:visible, .top button:visible').last().click();
  await dialog.getByRole('radio', { name: role }).check();
  await page.keyboard.press('Escape');
  await closed();
};

/** What the cashier finds in the report of the open shift. */
const cashThere = async (at) => {
  await workAs(at, /Cashier/);
  await at.go('#pos-shift');
  await at.sees('Cash that should be there');
  await at.page.waitForTimeout(400);
  return Number((await at.figure('Cash that should be there')).replaceAll(',', ''));
};

const writeVoucher = async ({ go, box, pick }, amount) => {
  await go('#books-voucher');
  await box('Paid to').fill('Corner store');
  await box('What for').fill('Pails');
  await pick('Kind of cost', '6050');
  await box('Amount').fill(amount);
};

const saveVoucher = async ({ button, sees, dialog, page, closed }) => {
  await button(/^Pay PHP/).click();
  await sees(/Voucher CV-/, dialog);
  await page.keyboard.press('Escape');
  await closed();
};

await check('books-drawer-voucher', 'cash paid out comes from the own drawer, or from one chosen by name', async (at) => {
  const { sees, box, go, keep, page, main, dialog, button } = at;
  const start = await cashThere(at);
  assert.ok(start > 500);

  await workAs(at, /Front desk/);
  await writeVoucher(at, '100');
  await sees('You have no open shift, so this does not count in any drawer.');
  assert.equal(await main.getByLabel(/^From which drawer/).count(), 0, 'A clerk is not offered the drawer of somebody else.');
  await keep('clerk');
  await saveVoucher(at);
  assert.equal(await cashThere(at), start, 'The drawer of somebody else is left alone.');

  await workAs(at, /Supervisor/);
  await writeVoucher(at, '200');
  const drawer = box('From which drawer?');
  assert.equal(await drawer.locator('option:checked').innerText(), 'No drawer');
  await box('Paid from').selectOption('1050');
  await drawer.waitFor({ state: 'detached' });
  await box('Date').waitFor();
  await box('Paid from').selectOption('1010');
  await drawer.selectOption({ label: THEIRS });
  await sees('It is counted in the shift of this person. Tell them.');
  // The report of a shift counts one day, so its money cannot carry another date.
  await sees(/the day of the shift\. If the paper has another date, write it in the reference/);
  assert.equal(await main.getByLabel('Date', { exact: true }).count(), 0);
  await keep('supervisor');
  await saveVoucher(at);
  await go('#books-deposits');
  await button('Deposit to the bank').click();
  assert.equal(await box('From which drawer?', dialog).locator('option:checked').innerText(), THEIRS);
  await keep('deposit');
  await page.keyboard.press('Escape');
  assert.equal(await cashThere(at), start - 200);

  await writeVoucher(at, '50');
  assert.equal(await main.getByText(/no open shift/).count() + await main.getByLabel(/^From which drawer/).count(), 0, 'The own drawer needs no question.');
  await saveVoucher(at);
  assert.equal(await cashThere(at), start - 250);
}, { business: 'shop', role: 'Cashier', start: 'pos-shift' });

await check('books-drawer-payment', 'a payment of an account goes into the own drawer, or into one chosen by name', async (at) => {
  const { sees, box, go, keep, main, dialog, button, closed } = at;
  const start = await cashThere(at);
  const account = async () => {
    await go('#books-receivables');
    await sees('Owed to the business');
    await main.locator('tbody tr').first().getByRole('button').first().click();
    await sees('Not paid yet');
  };

  await workAs(at, /Front desk/);
  await account();
  await sees('You have no open shift');
  assert.equal(await button('Receive a payment').getAttribute('aria-disabled'), 'true');
  assert.equal(await main.getByRole('button', { name: THEIRS }).count(), 0);
  await keep('clerk');

  await workAs(at, /Supervisor/);
  await account();
  await sees('You have no open shift');
  await keep('supervisor');
  await button(THEIRS).click();
  await button('Receive a payment').click();
  assert.equal(await box('Into which drawer?', dialog).locator('option:checked').innerText(), THEIRS);
  await box('Amount to pay').fill('100');
  await dialog.getByRole('radio', { name: 'Cash', exact: true }).check();
  await keep('payment');
  await button('Save the payment of PHP 100.00').click();
  await closed();
  assert.equal(await cashThere(at), start + 100);
}, { business: 'shop', role: 'Cashier', start: 'pos-shift' });

await check('books-drawer-keeper', 'a bookkeeper reads beforehand who records a payment of a customer', async (at) => {
  const { sees, go, keep, main } = at;
  await go('#books-receivables');
  await sees('Owed to the business');
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await sees('Not paid yet');
  await sees('A cashier records payments');
  await sees(/also a cheque, a card or a bank transfer\. A cashier with an open shift, a supervisor or the owner does it/);
  assert.equal(await main.getByRole('button', { name: /Receive a payment|Open a shift/ }).count(), 0);
  await keep('keeper');
}, { business: 'shop', role: 'Bookkeeper', start: 'books-receivables' });

await check('books-drawer-keeper-hotel', 'a bookkeeper reads on the bill of a guest who takes the payment', async (at) => {
  const { sees, go, keep, main } = at;
  await go('#hotel-bookings');
  await main.locator('tbody tr').filter({ hasText: 'In house' }).first().getByRole('button').first().click();
  await sees('Left to pay');
  await sees('A cashier records payments');
  assert.equal(await main.getByRole('button', { name: /Take payment|Take deposit|Open a shift/ }).count(), 0);
  await keep('bill');
  await go('#hotel-shift');
  await sees('A cashier records payments');
  await sees('Earlier shifts');
  assert.equal(await main.getByRole('button', { name: /Open the shift/ }).count(), 0);
  await keep('shift');
}, { business: 'hotel', role: 'Bookkeeper', start: 'hotel-bookings' });

await check('books-drawer-keeper-project', 'a bookkeeper still records what a client pays for a project', async (at) => {
  const { sees, go, keep, main, button, dialog } = at;
  await go('#books-receivables');
  await sees('Owed to the business');
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await sees('Not paid yet');
  assert.equal(await main.getByText('A cashier records payments').count(), 0);
  await button('Receive a payment').click();
  await sees('Amount to pay', dialog);
  await keep('project');
}, { role: 'Bookkeeper', start: 'books-receivables' });
