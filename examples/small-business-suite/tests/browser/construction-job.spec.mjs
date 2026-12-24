// One job from the quotation to the payment, on the practice contractor: every step on the screens, and the books equal at the end.
// Run: node tests/browser/construction-job.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

async function addProject({ button, box, dialog, closed, sees, keep }) {
  await button('New project').click();
  await box('Name of the project').fill('Store extension, Mansasa');
  await box('Client').fill('Adela Romanos');
  await dialog.page().getByRole('option', { name: /Add new client/ }).click();
  await box('Phone').fill('0917 555 0144');
  await box('Where the work is').fill('Mansasa District');
  await keep('new-project');
  await button('Add the project').click();
  await closed();
  await sees('Store extension, Mansasa');
  await keep('project-new');
}

/** The form is ready for the next work item once the last one is saved. */
async function emptied(input) {
  for (let turn = 0; turn < 100 && await input.inputValue() !== ''; turn += 1) await input.page().waitForTimeout(50);
  assert.equal(await input.inputValue(), '');
}

async function makeQuotation(at) {
  const { button, box, dialog, closed, sees, keep, pick, page } = at;
  await button('Make the quotation').click();
  await box('Indirect cost').fill('10');
  await box('Contingency').fill('0');
  await box('Profit').fill('10');
  await keep('new-quotation');
  await button('Add the work items', dialog).click();
  await closed();
  await sees('No work items yet');
  await button('Add work items').click();
  await pick('Work', 'Hollow block wall', dialog);
  await box('How much').fill('100');
  await sees(/This item comes to/, dialog);
  await dialog.getByText('Price of one unit').first().click();
  await keep('work-item');
  await button('Add the work item', dialog).click();
  await emptied(box('How much'));
  await page.getByRole('radio', { name: 'Write it here' }).or(page.getByRole('button', { name: 'Write it here' })).first().click();
  await box('Subcontractor').fill('10000');
  await box('Work, as the client reads it').fill('Roll-up door');
  await box('How much').fill('1');
  await box('Unit', dialog).fill('set');
  await pick('Part of the work', 'Metal works', dialog);
  // 10,000 and 10% and 10% is 12,000; with 12% VAT 13,440.
  await sees('PHP 13,440.00', dialog);
  await button('Add the work item', dialog).click();
  await emptied(box('How much'));
  await button('Done', dialog).click();
  await closed();
  await sees('Price to the client');
  await keep('quotation');
}

async function sendAndSign(at) {
  const { button, box, dialog, closed, sees, keep, page } = at;
  await button('Print').click();
  await sees('Offered by', dialog);
  await keep('quotation-print');
  await page.keyboard.press('Escape');
  await closed();
  await button('Give it to the client').click();
  await button('It goes to the client', dialog).click();
  await closed();
  await button('The client accepts').click();
  await box('Advance payment').fill('20');
  await keep('sign');
  await button('Sign the contract').click();
  await closed();
  await sees('With the client');
  await keep('project-signed');
  await button('Bill the advance').click();
  await button('Bill the advance', dialog).click();
  await closed();
}

async function billAndCollect(at) {
  const { button, box, dialog, closed, sees, keep, page, main, text } = at;
  await button('Bill the work done', main).click();
  await box('Percent done, Roll-up door').fill('50');
  await sees('PHP 6,720.00');
  await keep('bill-work');
  await button('Check the amounts').click();
  await sees('The client pays now');
  const shown = await text();
  // Half of 13,440 is 6,720; 10% retention and 20% of the advance come off.
  assert.match(shown, /This billing VAT included 6,720\.00/);
  assert.match(shown, /Held by the client until the work is finished -672\.00/);
  assert.match(shown, /already received -1,344\.00/);
  assert.match(shown, /The client pays now 4,704\.00/);
  assert.match(shown, /720\.00 is VAT/);
  await keep('bill-check');
  await button('Save the billing').click();
  await sees('The billing is saved');
  await button('Print the statement').click();
  await sees('Not an official receipt', dialog);
  await keep('statement-print');
  await page.keyboard.press('Escape');
  await closed();
  await button('Go to the project').click();
  await button('Record a payment').click();
  await sees('The client owes now', dialog);
  await keep('payment');
  await button(/^Save the payment/).click();
  await closed();
  await page.getByRole('tab', { name: /Billings/ }).click();
  await keep('billings');
}

async function booksAreEqual({ go, button, sees, text, keep, main }) {
  await go('#books-post');
  await sees('What will be posted').catch(() => {});
  await main.getByRole('table').first().waitFor();
  await keep('post-the-day');
  await button('Post the day', main).click();
  await sees('Nothing new to post');
  await go('#reports-trial-balance');
  await sees('Equal');
  const [, debit, credit] = (await text()).match(/Debit balances PHP ?([0-9,.]+) Credit balances PHP ?([0-9,.]+)/);
  assert.notEqual(debit, '0.00');
  assert.equal(debit, credit);
  await keep('trial-balance');
}

await check('construction-job', 'quotation, contract, billing, payment and the books', async (at) => {
  await addProject(at);
  await makeQuotation(at);
  await sendAndSign(at);
  await billAndCollect(at);
  await booksAreEqual(at);
});
