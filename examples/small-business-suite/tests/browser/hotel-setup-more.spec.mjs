// Runs with plain node: node tests/browser/hotel-setup-more.spec.mjs
// Terms for events and days to pay, the pages about sign-ins, and the word COPY on a paper that was printed before.
import assert from 'node:assert/strict';
import { check, openShift } from './hotel-browser.mjs';

const TERMS = 'Half is due on booking.\nNothing is given back in the last week.';

await check('more', 'terms for events, days to pay and sign-ins', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  await go('#setup-business');
  await box('Terms for events, on the event contract').fill(TERMS);
  await button('Save the details').click();
  await sees('Business details saved', page);
  await page.reload();
  await main.getByLabel(/^Terms for events/).waitFor();
  assert.equal(await main.getByLabel(/^Terms for events/).inputValue(), TERMS);

  await go('#setup-customers');
  await button('Add customer').click();
  await box('Last name', dialog).fill('Abad');
  await box('Days to pay', dialog).fill('45');
  await keep('customer');
  await button('Save', dialog).click();
  await closed();
  await main.getByRole('button', { name: /Abad/ }).first().click();
  await sees('45 days', dialog);
  await button('Change the details', dialog).click();
  assert.equal(await box('Days to pay', dialog).inputValue(), '45');
  await button('Cancel', dialog).click();
  await closed();

  await go('#setup-staff');
  await sees('Who can sign in');
  assert.equal(await main.locator('ol li').count(), 6, 'A step for each thing the administrator does.');
  assert.match(await text(), /not from this page/);
  await keep('staff');
  await go('#setup-my-account');
  await sees('The practice copy has no passwords');
  await keep('my-account');
}, { role: 'Owner' });

await check('staff', 'the staff list says who can sign in and what is still needed, and who left is not chosen any more', async (hotel) => {
  const { main, dialog, keep, button, box, go, sees, closed, text } = hotel;
  await openShift(hotel);
  await go('#setup-staff');
  await button('Add a person').click();
  await box('Name', dialog).fill('Dan Lim');
  await sees('must be one of these', dialog);
  await box('Position', dialog).fill('cashier');
  await sees('A name on this list cannot sign in yet', dialog);
  await sees('--sign-in "Dan Lim=dan"', dialog);
  await button('Save', dialog).click();
  await closed();
  await sees('Cannot sign in');

  const change = (name) => main.getByText(name, { exact: true }).first().click();
  await change('Liza Santos');
  await box('Works here', dialog).uncheck();
  await button('Save', dialog).click();
  await sees('This is you', dialog);
  await button('Cancel', dialog).click();
  await closed();

  await change('Mark Rivera');
  assert.equal(await dialog.getByText('can still sign in').count(), 0);
  await box('Works here', dialog).uncheck();
  await sees('Mark Rivera has left but can still sign in', dialog);
  await sees(/--left/, dialog);
  await keep('leaves');
  await button('Save', dialog).click();
  await closed();
  await sees('Mark Rivera has left but can still sign in');
  await sees('Has left');
  await sees('Can still sign in');
  assert.doesNotMatch(await text(), /Locked on|no longer sign in/);
  await keep('left');
}, { role: 'Owner' });

await check('copy', 'a second print says COPY, and a payment is voided by a supervisor', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const paper = page.locator('.sheet-holder [data-print]');
  const isCopy = async () => /COPY/.test(await paper.innerText());
  const open = async (what) => { await button('Print bill').click(); await button(what, dialog).click(); await paper.waitFor(); };
  const print = async () => { await button(/^Print/, dialog.last()).click(); await page.evaluate(() => window.dispatchEvent(new Event('afterprint'))); };
  const close = async () => { await page.keyboard.press('Escape'); await closed(); };
  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Rosa Lim');
  await page.getByText('Add new guest').first().click();
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Rosa Lim' }).waitFor();

  await open('Bill, full page');
  assert.equal(await isCopy(), false, 'The first one is not a copy.');
  await close();
  await open('Bill, full page');
  assert.equal(await isCopy(), false, 'Looking at it is not printing it.');
  await print();
  await paper.getByText(/COPY/).waitFor();
  await close();
  await open('Bill, small roll');
  assert.equal(await isCopy(), true, 'The same bill on other paper is a copy.');
  await keep('copy');
  await close();
  await open('Registration card');
  assert.equal(await isCopy(), false, 'Another paper has its own first print.');
  await close();

  await button(/^Add charge/).click();
  await dialog.getByPlaceholder(/^Laundry/).fill('towel');
  await page.getByRole('option', { name: /Extra towel/ }).first().click();
  await button('Add to the bill', dialog).click();
  await closed();
  await main.getByRole('button', { name: /^Open Extra towel/ }).waitFor();
  await open('Bill, full page');
  assert.equal(await isCopy(), false, 'A bill with a new charge is a new paper.');
  await close();

  await button(/^Take payment/).click();
  await button(/^Exact/, dialog).click();
  await button(/^Save the payment/, dialog).click();
  await closed();
  await main.getByRole('table', { name: 'Payments' }).getByRole('button', { name: /^Open/ }).first().click();
  await button('Void', dialog).click();
  await dialog.getByLabel(/^Why is it voided/).fill('Counted twice');
  await dialog.getByLabel(/^Approved by/).selectOption({ index: 1 });
  await button('Void it', dialog).click();
  await closed();
  await button(/^Take payment/).waitFor();
});
