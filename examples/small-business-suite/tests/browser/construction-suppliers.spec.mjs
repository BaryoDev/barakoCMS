// What a project buys on account, from the cost to the last payment: the supplier is asked for, stands in what is owed, and an old cost without one gets it.
// Run: node tests/browser/construction-suppliers.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

const TOTAL = '21,504.00';

/** One signed project, two ways to pay, and `more` that a check needs. */
const sample = (more = '') => {
  const files = sampleWith(`
  const step = (contentType, data) => ({ op: 'create', contentType, id: newId(), data });
  await store.batch([step('staff', { Name: 'Owner', Position: 'Owner', UserId: users.find((user) => user.role === 'Owner').id }),
    step('payMethod', { Name: 'North bank', Kind: 'BankTransfer', Sort: 1, NeedsReference: true }), step('payMethod', { Name: 'Office cash', Kind: 'Cash', Sort: 2 }), step('payMethod', { Name: 'Charge to account', Kind: 'OnCredit', Sort: 3 }),
    step('taxSetting', { EffectiveFrom: '2020-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' })], { key: newId() });
  await run(books.setUpChart, {});
  const { id: project } = await run(commands.createProject, { name: 'Sample house' });
  const made = await run(commands.createEstimate, { project, kind: 'Contract', items: [{ itemNo: 'A', division: 'Site works', description: 'Fill', unit: 'cu m', qty: 100, material: 1000 }] });
  await run(commands.sendEstimate, { estimate: made.id });
  await run(commands.acceptEstimate, { estimate: made.id, retentionRate: 0, advanceRate: 0 });
  ${more}`);
  return Object.fromEntries(Object.entries(files).map(([name, text]) => [name, text.replace("['construction', 'books']", "['construction', 'inventory', 'books']")]));
};

/** The credit left on accounts payable in the trial balance, once the day is posted. */
async function inTheBooks({ go, main, button, sees, page }) {
  await go('#books-post');
  await sees(/Post the day/);
  for (let left = 0; left < 3 && await main.getByRole('button', { name: /^Post / }).count() > 0; left++) {
    await button(/^Post /, main).click();
    await page.waitForTimeout(400);
  }
  await go('#reports-trial-balance');
  const row = main.getByText(/Accounts payable/).first();
  await row.waitFor();
  return (await main.innerText()).replace(/\s+/g, ' ').match(/Accounts payable[^0-9]*([0-9,]+\.[0-9]{2})/)?.[1];
}

await check('construction-on-account', 'cement on account asks for the supplier, is owed in every place, and is paid in two payments', async (at) => {
  const { button, box, sees, keep, main, dialog, closed, go, page } = at;
  await go('#construction-costs');
  await box('What').fill('Cement');
  await box('Quantity').fill('76.8');
  await box('Price of one').fill('280');
  await button('Post the cost', main).click();
  await sees('Choose who is paid later.');
  await box('Bought from').click();
  await box('Bought from').fill('Sample Hardware');
  await page.getByRole('option', { name: /Add new supplier/ }).click();
  await dialog.waitFor();
  assert.equal(await box('Name', dialog).inputValue(), 'Sample Hardware');
  await box(/Days? to pay|days/i, dialog).fill('30');
  await keep('new-supplier');
  await button('Save the supplier', dialog).click();
  await closed();
  await sees(/^Due .*, 30 days after this date/);
  await keep('cost');
  await button('Post the cost', main).click();
  await sees(/^Cement posted, PHP 21,504\.00|^Cement/, page.locator('body'));
  await go('#reports-payables');
  await sees('Sample Hardware');
  assert.match(await at.text(), /21,504\.00/);
  await keep('owed');
  assert.equal(await inTheBooks(at), TOTAL);
  await go('#inventory-suppliers');
  await sees('Sample Hardware');
  assert.equal(await at.figure('We owe'), TOTAL);
  await main.getByText('Sample Hardware').first().click();
  await sees('Cement');
  await keep('supplier');
  for (const [amount, left] of [['20000', '1,504.00'], ['1504', '0.00']]) {
    await button(/^Pay this/, main).click();
    await dialog.getByRole('radio', { name: 'Office cash' }).check();
    await box('Amount', dialog).fill(amount);
    await button('Save the payment', dialog).click();
    await closed();
    await page.waitForFunction((want) => document.querySelector('main').innerText.replace(/\s+/g, ' ').includes(want), left);
  }
  await page.getByRole('tab', { name: /Statement/ }).click();
  await keep('statement');
  await go('#reports-payables');
  await sees('Nothing is owed');
}, { extra: sample(), business: 'sample' });

const OLD = `await store.batch(['Gravel', 'Sand'].map((what, index) => step('projectCost', { Project: project, Kind: 'Material', BusinessDate: today, Period: today.slice(0, 7), Description: what, Party: 'Sample Quarry', Qty: 1, Unit: 'lot',
    Rate: 1000 + index * 500, VatRate: 0, PriceIncludesVat: true, PaidFrom: 'Payable' })), { key: newId() });`;

await check('construction-unnamed', 'old costs without a supplier stand as No supplier named, and get one', async (at) => {
  const { button, sees, keep, main, dialog, closed, go, page, box } = at;
  await go('#reports-payables');
  await sees('No supplier named');
  await keep('owed');
  await main.getByText('No supplier named').first().click();
  await sees('What is owed, but does not say to whom');
  await sees('Gravel');
  await keep('list');
  await button(/^Name it\s+for Gravel/, main).click();
  await box('Supplier', dialog).click();
  await box('Supplier', dialog).fill('Sample Quarry');
  await page.getByRole('option', { name: /Add new supplier/ }).click();
  await button('Save the supplier', dialog.last()).click();
  await page.getByText('Add a supplier').waitFor({ state: 'detached' });
  await sees('Also for the other 1 cost bought from Sample Quarry', dialog);
  await keep('name-it');
  await button('Name the supplier', dialog).click();
  await closed();
  await sees('Nothing is left here');
  await go('#inventory-suppliers');
  await sees('Sample Quarry');
  assert.equal(await at.figure('We owe'), '2,500.00');
  assert.equal(await main.getByText(/no supplier named/i).count(), 0);
}, { extra: sample(OLD), business: 'sample' });

const BILLED = `await run(commands.billProgress, { project, percents: [{ item: made.items[0], percent: 50 }] });`;

await check('construction-ways', 'a payment of a client is taken by the ways to pay of the business', async (at) => {
  const { button, box, sees, keep, main, dialog, closed, page } = at;
  await main.getByText('Sample house').first().click();
  await button('Record a payment', main).click();
  await dialog.getByText('North bank').waitFor();
  assert.deepEqual(await dialog.locator('.choice-one').allInnerTexts(), ['North bank', 'Office cash']);
  await dialog.getByRole('radio', { name: 'North bank' }).check();
  await button(/^Save the payment/, dialog).click();
  await sees('Type the reference number.', dialog);
  await keep('collect');
  await box('Cheque or reference number', dialog).fill('N-1');
  await button(/^Save the payment/, dialog).click();
  await closed();
  await page.getByRole('tab', { name: /Billings/ }).click();
  await sees(/North bank/);
  await keep('billings');
}, { extra: sample(BILLED), business: 'sample' });

await check('shop-voucher', 'a voucher in a shop offers no costs of projects', async ({ box, page, keep }) => {
  await box('Kind of cost').click();
  await page.getByRole('option').first().waitFor();
  await box('Kind of cost').fill('project');
  await page.waitForTimeout(300);
  assert.equal(await page.getByRole('option', { name: /Project/ }).count(), 0);
  await keep('no-projects');
}, { role: 'Cashier', business: 'shop', start: 'books-voucher' });
