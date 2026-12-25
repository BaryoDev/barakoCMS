// Runs with plain node: node tests/browser/pos-drawers.spec.mjs [part of a name]
// Whose drawer the till sells from, while another cashier works: a clerk only from their own, a supervisor also from one chosen by name.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';

if ('clerk'.includes(wanted)) {
  await check('drawer-clerk', 'a clerk without a shift is not put into the drawer of the cashier', async ({ page, main, keep, scan, button, go, sees }) => {
    await sees('You have no open shift');
    assert.equal(await main.getByRole('button', { name: /^Store, / }).count(), 0);
    await scan('RIC-01');
    await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
    await keep('sell');
    await page.keyboard.press('F9');
    assert.equal(await page.getByRole('dialog').count(), 0);
    await go('#pos-shift');
    await sees('Count the cash in the drawer before the first sale.');
    await button('Open the shift', main).waitFor();
    assert.equal(await main.getByRole('button', { name: 'Count and close the shift' }).count(), 0);
    await keep('open-own');
  }, { role: 'Front desk' });
}

if ('supervisor'.includes(wanted)) {
  await check('drawer-supervisor', 'a supervisor chooses the drawer by name, and their name is on the money', async ({ page, main, dialog, keep, scan, button, go, sees, closed }) => {
    await sees('You have no open shift');
    await keep('choose');
    await button(/^Store, /, main).click();
    await sees('It is counted in the shift of this person. Tell them.');
    await scan('RIC-01');
    await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
    await keep('sell');
    await page.keyboard.press('F9');
    await button(/^Exact/, dialog).click();
    await page.keyboard.press('Enter');
    await closed();
    await sees('No change to give');
    await go('#pos-shift');
    const payments = main.getByRole('region', { name: 'Payments in this shift' });
    await payments.getByRole('textbox').or(payments.getByRole('searchbox')).first().fill('Luis Amper');
    await payments.getByText('Luis Amper').first().waitFor();
    await keep('shift');
  }, { role: 'Supervisor' });
}

if ('bookkeeper'.includes(wanted)) {
  await check('drawer-bookkeeper', 'a Bookkeeper reads accounts, sales and shifts, and is offered no money that only a shift can take', async ({ main, keep, go, sees, button, page }) => {
    const absent = async (name) => assert.equal(await main.getByRole('button', { name }).count(), 0, `${name} should not be offered`);
    await go('#pos-accounts');
    await button(/^Open Marites/, main).click();
    await sees('Sales not paid yet');
    await sees('A cashier records payments');
    await absent(/Collect/);
    await absent('Open a shift');
    await keep('account');
    await button(/^Open .*S-\d/, main).click();
    await sees('What was sold');
    await sees('A cashier records payments');
    await absent(/^Collect/);
    await absent('Take goods back');
    await keep('sale');
    await go('#pos-shift');
    await sees('Earlier shifts');
    await sees('A cashier records payments');
    await absent('Open the shift');
    assert.equal(await page.getByLabel(/^Pieces of/).count(), 0);
    await keep('shifts');
    await button(/^Open .*SH-\d/, main).click();
    await sees('Cash in the drawer');
    await absent('Open a new shift');
    await absent(/^Count and close/);
    await button('Print the shift report').waitFor();
    await keep('closed-shift');
  }, { role: 'Bookkeeper', start: 'pos-accounts' });
}
