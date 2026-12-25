// Setup in a shop: only what a shop has, the settings of the till, and a way to pay that is switched off. Runs with plain node: node tests/browser/setup-shop.spec.mjs
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

await check('setup-shop', 'the settings of a shop, without a word about rooms', async ({ page, main, dialog, box, button, go, sees, closed, text, keep }) => {
  const heading = (name) => main.getByRole('heading', { level: 1, name }).waitFor();
  await heading('Business');
  await box('Weekly limit of one customer').waitFor();
  assert.doesNotMatch(await text(), /Check-in|House rules|Terms for events|night/);
  await sees('Nobody has confirmed these amounts');
  assert.match(await text(), /Ask your accountant or the DTI .* for the ones in force/);
  await keep('business');

  await box('Discount on basic goods').fill('');
  await button('Save the details').click();
  await sees('Fill in both the discount and the weekly limit, or neither.');
  await box('Discount on basic goods').fill('5');
  await box('Weekly limit of one customer').fill('3000');
  await box('Confirmed by').fill('Ms. Sample, January');
  await box('Usual days to pay').fill('20');
  const supervisor = box('Taking goods off a sale that is not saved yet needs a supervisor');
  assert.equal(await supervisor.isChecked(), true, 'as it was before there was a choice');
  await supervisor.uncheck();
  await button('Save the details').click();
  await sees('Business details saved', page);
  await page.getByRole('button', { name: /Close this message|Dismiss|Close/ }).last().click();
  await page.getByText('Business details saved').waitFor({ state: 'detached' });
  // Saved a second time on the same page, and still there after the page is opened again.
  await box('Usual days to pay').fill('25');
  await button('Save the details').click();
  await sees('Business details saved', page);
  await page.reload();
  await box('Weekly limit of one customer').waitFor();
  assert.deepEqual([await box('Weekly limit of one customer').inputValue(), await box('Discount on basic goods').inputValue(), await box('Usual days to pay').inputValue(), await supervisor.isChecked()].map(String), ['3,000.00', '5', '25', 'false']);
  assert.equal(await main.getByText('Nobody has confirmed').count(), 0);

  await go('#setup-items');
  await heading('Items');
  assert.doesNotMatch(await text(), /besides rooms|the desk/i);

  await go('#setup-pay-methods');
  await heading('Ways to pay');
  await button('Change Cash').click();
  await box('In use', dialog).uncheck();
  await button('Save', dialog).click();
  await sees('This is the only way to pay in cash', dialog);
  await button('Cancel', dialog).click();
  await closed();
  await button('Change Cheque').click();
  await box('In use', dialog).uncheck();
  await keep('off');
  await button('Save', dialog).click();
  await closed();
  await sees('Not in use');
  await keep('ways');
}, { role: 'Owner', start: 'setup-business' });

await check('paying', 'a way to pay that is switched off is not offered at the till, and old sales keep its name', async ({ page, main, dialog, box, button, go, sees, closed, scan, signAs }) => {
  const switchOff = async (name) => {
    await button(`Change ${name}`).click();
    await box('In use', dialog).uncheck();
    await button('Save', dialog).click();
  };
  await switchOff('GCash');
  await sees(/GCash was used in SH-\S+, which is still open/, dialog);
  await button('Cancel', dialog).click();
  await closed();
  await switchOff('Cheque');
  await closed();
  await sees('Not in use');

  await signAs('Cashier');
  await go('#pos-sell');
  await scan('CAN-01');
  await main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem').first().waitFor();
  await page.keyboard.press('F9');
  await dialog.getByText('GCash', { exact: true }).waitFor();
  assert.equal(await dialog.getByText('Cheque', { exact: true }).count(), 0);
}, { role: 'Owner', start: 'setup-pay-methods' });
