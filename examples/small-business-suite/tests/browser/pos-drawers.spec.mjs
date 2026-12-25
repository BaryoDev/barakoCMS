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
