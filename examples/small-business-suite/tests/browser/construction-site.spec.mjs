// What a contractor does between billings, on the practice contractor: costs, labour, a variation order, a unit cost, and the end of a project.
// Run: node tests/browser/construction-site.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

await check('construction-costs', 'materials, labour and taking a cost back', async (at) => {
  const { go, box, button, sees, keep, page, dialog, main, because, text } = at;
  await go('#construction-costs');
  await sees('Posted for');
  await box('What').fill('Portland cement');
  await box('Quantity').fill('20');
  await box('Unit').fill('bag');
  await box('Price of one').fill('280');
  await sees('PHP 5,600.00');
  await box('The supplier\'s bill shows VAT').check();
  await keep('material');
  await button('Post the cost').click();
  await page.getByText('Portland cement posted, PHP 5,600.00').waitFor();
  assert.equal(await box('What').inputValue(), '');
  await main.getByText('Portland cement').first().click();
  await sees('Paid or owed', dialog);
  assert.match(await text(dialog), /Cost without VAT PHP ?5,000\.00/);
  await keep('cost');
  await button('Take it back').click();
  await because('Wrong quantity');
  await dialog.last().getByRole('button', { name: 'Take it back' }).click();
  await dialog.waitFor({ state: 'detached' });
  await page.getByRole('radio', { name: 'Labour' }).or(page.getByRole('button', { name: 'Labour' })).first().click();
  await button('Everyone, a whole day').waitFor();
  await keep('labour');
  await button('Everyone, a whole day').click();
  await button(/^Post PHP/).click();
  await sees(/more than one day/);
  await box('This is overtime, on top of their day').check();
  await button(/^Post PHP/).click();
  await page.getByText(/workers posted/).waitFor();
});

await check('construction-variation', 'a variation order is accepted into the contract', async (at) => {
  const { go, button, sees, keep, page, dialog, main, closed } = at;
  await go('#construction-projects');
  await main.getByText('Covered court, Cogon').first().click();
  await sees('With the client');
  await keep('project');
  await page.getByRole('tab', { name: 'Budget' }).click();
  await sees(/Spent (more|less) than planned/);
  await keep('budget');
  await page.getByRole('tab', { name: /Quotations/ }).click();
  await main.getByText('Bleachers').first().click();
  await button('The client accepts').click();
  await button('Add it to the contract').click();
  await closed();
  await sees('With the client');
  await page.getByRole('tab', { name: /Billings/ }).click();
  await sees(/Variation order: Bleachers/);
  await main.getByText(/Variation order: Bleachers/).first().click();
  await sees('The contract changes by', dialog);
  await keep('entry');
});

await check('construction-unit-cost', 'a unit cost is worked out from materials and a crew', async (at) => {
  const { go, box, button, sees, keep, text, page, main } = at;
  await go('#construction-unit-cost');
  await box('Work').fill('Ceiling board');
  await box('Code').fill('CLG');
  await box('Unit').fill('sq m');
  const [material, crew] = [main.getByRole('group', { name: 'Materials for one unit, line 1' }), main.getByRole('group', { name: 'Crew for a day, line 1' })];
  await box('Name', material).fill('Fiber cement board');
  await box('Quantity', material).fill('0.35');
  await box('Unit', material).fill('sheet');
  await box('Price of one', material).fill('500');
  await box('Name', crew).fill('Carpenter');
  await box('Quantity', crew).fill('1');
  await box('Price of one', crew).fill('800');
  await box('How much the crew does in a day').fill('10');
  // 0.35 sheets at 500 is 175; 800 a day over 10 sq m is 80.
  assert.match(await text(), /One sq m 255\.00/);
  await keep('unit-cost');
  await button('Save the unit cost').click();
  await page.getByText('Ceiling board costs PHP 255.00 for one sq m').waitFor();
  await sees('Excavation by hand');
}, { role: 'Site engineer' });

await check('construction-finish', 'the work is finished and the retention released', async (at) => {
  const { go, button, sees, keep, main, dialog, closed, page } = at;
  await go('#construction-projects');
  await main.getByText('Covered court, Cogon').first().click();
  await button('Work is finished').click();
  await dialog.getByRole('button', { name: 'The work is finished' }).click();
  await closed();
  await sees('Work finished');
  await button('Release the retention').click();
  await button(/^Bill PHP/).click();
  await page.getByText(/^Retention of PHP .* billed$/).waitFor();
  await button('Record a payment').waitFor();
  await keep('finished');
});
