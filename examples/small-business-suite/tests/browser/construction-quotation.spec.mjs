// Changing a quotation before and after the client sees it, on the practice contractor.
// Run: node tests/browser/construction-quotation.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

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

const LONG = sampleWith(`
  const { id: project } = await run(commands.createProject, { name: 'Six-storey building', customer: { LastName: 'Dalisay', Company: 'Dalisay Realty' } });
  const items = Array.from({ length: 400 }, (_, n) => ({ division: 'Floor ' + (n % 6 + 1), description: 'Work ' + (n + 1), unit: 'lot', qty: 1, material: 100 }));
  const { id } = await run(commands.createEstimate, { project, items: items.slice(0, 90) });
  for (let at = 90; at < 400; at += 90) await run(commands.addItems, { estimate: id, items: items.slice(at, at + 90) });
  await run(commands.sendEstimate, { estimate: id });
`);

await check('construction-long', 'a new version and other percentages for 400 work items', async (at) => {
  const { button, box, sees, keep, page, dialog, main, closed } = at;
  await main.getByText('Six-storey building').first().click();
  await page.getByRole('tab', { name: /Quotations/ }).click();
  await main.getByText('Quotation, version 1').first().click();
  await sees('Price to the client');
  assert.equal(await price(at), 40000);
  await button('Make a new version').click();
  await main.getByRole('heading', { name: 'Quotation, version 2' }).waitFor();
  await page.getByText('All 400 work items are in').first().waitFor({ timeout: 60000 });
  await button('Give it to the client', main).waitFor();
  assert.equal(await price(at), 40000);
  await button('Percentages and terms').click();
  await box('Profit').fill('25');
  await button('Price the work again').click();
  await closed();
  await main.getByRole('heading', { name: 'Quotation, version 3' }).waitFor();
  await main.getByText('Price to the client').waitFor();
  await page.waitForFunction(() => /Price to the client 50,000\.00/.test(document.querySelector('main').innerText.replace(/\s+/g, ' ')), null, { timeout: 60000 });
  await keep('400-items');
  await button('Give it to the client', main).click();
  await button('It goes to the client', dialog).click();
  await closed();
  await sees('With the client');
}, { business: 'sample', extra: LONG });

const HALF = sampleWith(`
  const { id: project } = await run(commands.createProject, { name: 'Six-storey building' });
  const items = Array.from({ length: 180 }, (_, n) => ({ division: 'Floor ' + (n % 6 + 1), description: 'Work ' + (n + 1), unit: 'lot', qty: 1, material: 100 }));
  const { id } = await run(commands.createEstimate, { project, items: items.slice(0, 90) });
  await run(commands.addItems, { estimate: id, items: items.slice(90) });
  await run(commands.sendEstimate, { estimate: id });
  await run(commands.reviseEstimate, { estimate: id });
`);

await check('construction-half', 'a draft whose copying was stopped says so and is completed', async (at) => {
  const { button, sees, keep, page, main } = at;
  await main.getByText('Six-storey building').first().click();
  await page.getByRole('tab', { name: /Quotations/ }).click();
  await main.getByText('Quotation, version 2').first().click();
  await sees('This quotation is not complete');
  await sees('40 of 180 work items are in.');
  assert.equal(await main.getByRole('button', { name: /Give it to the client|Print|Add work items|Percentages/ }).count(), 0);
  await keep('half');
  await button('Put in the rest').click();
  await page.getByText('All 180 work items are in').first().waitFor();
  await button('Give it to the client', main).waitFor();
  assert.equal(await price(at), 18000);
}, { business: 'sample', extra: HALF });
