// Runs with plain node: node tests/browser/pos-limits.spec.mjs [part of a name]
// What the till says before somebody does it: a customer without a credit limit, a payment on a first press of Enter, a second shift, and a late one.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';
const run = (name, ...rest) => (name.includes(wanted) ? check(name, ...rest) : null);

/** Opens a shift for late entries of yesterday in the name of whoever is signed in, as the page for refused entries does. */
async function openLate({ page, go }) {
  await page.evaluate(async () => {
    const { LocalStore } = await import('./engine/local-store.mjs');
    const { list } = LocalStore.prototype;
    LocalStore.prototype.list = function seen(...rest) { globalThis.suiteStore ??= this; return list.apply(this, rest); };
  });
  await go('#pos-accounts');
  await page.waitForFunction(() => globalThis.suiteStore);
  return page.evaluate(async () => {
    const [{ openLateShift }, { addDays, today }] = await Promise.all([import('./shell/closed-shift.mjs'), import('./shell/dates.mjs')]);
    return openLateShift(globalThis.suiteStore, { from: crypto.randomUUID(), day: addDays(today(), -1) });
  });
}

await run('no-limit', 'a customer without a credit limit is named as such before the cashier sells on account', async ({ page, main, dialog, keep, scan, button, box, sees, closed }) => {
  await scan('RIC-01');
  await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
  await page.keyboard.press('F6');
  await box('Find a customer', dialog).fill('Pilar Aumentado');
  await button('Add new customer', dialog).or(dialog.getByText(/Add new customer/).first()).first().click();
  await sees(/Until then each sale on account needs their approval/, dialog);
  await keep('new-customer');
  await button('Save the customer', dialog).click();
  await closed();
  await sees(/No credit limit yet. Each sale on account needs the owner or a supervisor/);
  await keep('sale');
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'On account' }).check();
  await sees(/has no credit limit yet/, dialog);
  await sees('The owner or a supervisor has to agree.', dialog);
  await keep('pay');
  await button('Finish the sale', dialog).click();
  await dialog.getByRole('alert').or(dialog.locator('[aria-invalid="true"]')).first().waitFor();
  assert.equal(await page.getByRole('dialog').count(), 1);
});

await run('collect', 'Enter right after the payment window opens saves nothing, and Exact is one press', async ({ page, main, dialog, keep, button, box, go, sees, closed }) => {
  await go('#pos-accounts');
  await button(/^Open Marites/, main).click();
  await button('Collect a payment').click();
  await box('Cash received', dialog).waitFor();
  await page.keyboard.press('Enter');
  await sees('Type the cash received, or press Exact.', dialog);
  assert.equal(await box('Cash received', dialog).inputValue(), '');
  await keep('enter');
  await box('Amount to pay', dialog).fill('100');
  await button(/^Exact/, dialog).click();
  assert.equal(await box('Cash received', dialog).inputValue(), '100.00');
  await button('Save the payment', dialog).click();
  await closed();
  await sees('Received on account');
});

await run('second-shift', 'who has a shift open sees it in place of the form for another one', async ({ page, main, keep, go, sees, button }) => {
  await go('#pos-shift');
  await sees(/Open now/, main);
  await button('Count and close the shift').waitFor();
  assert.equal(await page.getByLabel(/^Pieces of/).count(), 0);
  assert.equal(await main.getByRole('button', { name: 'Open the shift' }).count(), 0);
  await keep('own');
});

await run('late', 'a late shift is marked, and a new sale goes into the shift of today', async (shop) => {
  const { page, main, dialog, keep, scan, go, sees, button, closed, text } = shop;
  await openLate(shop);
  await go('#pos-shift');
  await sees(/A shift for late entries of .* is open/);
  await button('Count and close the shift').waitFor();
  await keep('both');
  await go('#pos-sell');
  await scan('RIC-01');
  await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
  await page.keyboard.press('F9');
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await sees('No change to give');
  await go('#pos-shift');
  await button('Look at it').click();
  await sees('This shift was entered late');
  await sees(/^Late: for /);
  await sees('No money was taken yet.');
  await keep('late');
  await button('Print the shift report').click();
  await button('Small roll', dialog).click();
  await page.locator('[data-print="shift-report"]').waitFor();
  assert.match(await text(page.locator('[data-print="shift-report"]')), /Late: for /);
  await keep('report');
});

await run('only-late', 'who has only a late shift open is asked to open the one of today', async (shop) => {
  const { main, keep, go, sees, button } = shop;
  await openLate(shop);
  await go('#pos-shift');
  await sees(/A shift for late entries of .* is open/);
  await button('Open the shift').waitFor();
  assert.equal(await main.getByRole('button', { name: 'Count and close the shift' }).count(), 0);
  await keep('only-late');
}, { role: 'Supervisor' });
