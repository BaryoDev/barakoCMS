// Changing a quotation before and after the client sees it, on the practice contractor.
// Run: node tests/browser/construction-quotation.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

const price = async ({ text }) => Number((await text()).match(/Price to the client ([0-9,]+\.[0-9]{2})/)[1].replaceAll(',', ''));

await check('construction-quotation', 'a work item, the percentages and a new version', async (at) => {
  const { button, box, sees, keep, page, dialog, main, closed, pick, go, text } = at;
  await go('#construction-projects');
  await button('New project').click();
  await box('Name of the project').fill('Fence, Booy');
  await pick('Client', 'Salvaleon');
  await button('Add the project').click();
  await closed();
  await button('Make the quotation').click();
  for (const [label, percent] of [['Indirect cost', '0'], ['Contingency', '0'], ['Profit', '0']]) await box(label).fill(percent);
  await button('Add the work items', dialog).click();
  await closed();
  await button('Add work items').click();
  await pick('Work', 'Excavation by hand', dialog);
  await box('How much').fill('10');
  await button('Add the work item', dialog).click();
  await page.getByText('Excavation by hand is added').first().waitFor();
  await button('Done', dialog).click();
  await closed();
  await sees('Price to the client');
  const first = await price(at);
  assert.equal(first, 4928); // 10 at 440 and 12% VAT.
  await button('Change Excavation by hand', main).click();
  await box('How much').fill('20');
  await button('Save the change').click();
  await closed();
  await main.getByText('20 cu m').first().waitFor();
  assert.equal(await price(at), 2 * first);
  assert.match(await text(), /1\. Excavation by hand/);
  await button('Percentages and terms').click();
  await box('Profit').fill('25');
  await box('Terms for the client').fill('Half on signing.');
  await button('Price the work again').click();
  await closed();
  await main.getByRole('heading', { name: 'Quotation, version 2' }).waitFor();
  assert.equal(await price(at), 12320);
  await button('Give it to the client').click();
  await button('It goes to the client', dialog).click();
  await closed();
  await button('The client said no').click();
  await at.because('Too expensive');
  await dialog.getByRole('button', { name: 'The client said no' }).click();
  await closed();
  await sees('Too expensive');
  await keep('declined');
  await button('Make a new version').click();
  await main.getByRole('heading', { name: 'Quotation, version 3' }).waitFor();
  assert.equal(await price(at), 12320);
  await sees('Half on signing.');
  await button('Go to the project').click();
  await page.getByRole('tab', { name: /Quotations ?3/ }).waitFor();
  await keep('versions');
});
