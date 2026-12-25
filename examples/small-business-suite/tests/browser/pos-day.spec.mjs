// Runs with plain node: node tests/browser/pos-day.spec.mjs
// A cashier's day: three items for a senior paid in two ways, one item brought back, the shift counted and closed, and the report of the day.
import assert from 'node:assert/strict';
import { barcode, check } from './pos-browser.mjs';

const amount = (text) => Number(text.replace(/,/g, ''));
/** The amount beside a label in a column of sums. */
const inSums = async (list, label) => amount(await list.locator('dt', { hasText: new RegExp(`^${label}$`) }).first().locator('xpath=following-sibling::dd').innerText());

await check('day', 'a senior sale, a return, the shift and the report of the day', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  const panel = (name) => main.getByLabel(name, { exact: true }).first();

  await go('#reports-till-day');
  await panel('Your sales').waitFor();
  const before = await inSums(main.getByLabel('How the sales were paid', { exact: true }).last(), 'Sales');
  await go('#pos-sell');
  await shop.scanBox.waitFor();

  await scan('10*MED-01');
  await scan(barcode(8));
  await scan('2*SNA-01');
  const sold = main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem');
  await sold.nth(2).waitFor();
  assert.equal(await sold.count(), 3);
  await keep('three-items');
  await button(/^Discount/, main).click();
  await button(/Senior citizen/, dialog).click();
  await box('Senior ID number', dialog).fill('osca-555');
  await box('Name on the ID', dialog).fill('Corazon Dela Pena');
  await sees(/comes off first/, dialog);
  await sees(/The VAT stays in/, dialog);
  await keep('senior');
  await page.keyboard.press('Enter');
  await closed();
  await sees('Senior, ID osca-555');
  const lines = main.getByLabel('How the total is made up');
  const total = await inSums(lines, 'To pay');
  const [gross, law, vatOff] = [await inSums(lines, 'Before discount'), await inSums(lines, 'Discount by law'), await inSums(lines, 'VAT taken off')];
  assert.ok(law < 0 && vatOff < 0);
  assert.equal(Math.round((gross + law + vatOff) * 100), Math.round(total * 100));
  await keep('discounted');

  await button(/^Pay/, main).click();
  await dialog.getByRole('radio', { name: 'GCash' }).check();
  await box('Amount', dialog).fill('20');
  await box('Reference number', dialog).fill('GC123');
  await button(/^Add 20.00/, dialog).click();
  await sees('Left to pay', dialog);
  await box('Cash received', dialog).fill('500');
  const change = (500 - (total - 20)).toFixed(2);
  await sees(change, dialog);
  await keep('second-payment');
  await page.keyboard.press('Enter');
  await closed();
  await sees('Give change');
  await sees(change);
  assert.equal(await main.getByRole('list', { name: 'Items in this sale' }).count(), 0);
  await keep('change');

  await button('Open this sale').click();
  await sees('What was sold');
  await keep('sale');
  await button('Print a copy').click();
  await page.locator('[data-print="sale-slip"]').waitFor();
  const slip = await text(page.locator('[data-print="sale-slip"]'));
  for (const said of ['COPY', 'Not an official receipt', 'Senior ID OSCA-555', 'CHANGE', change, 'Joy Salcedo']) assert.ok(slip.includes(said), `the slip should say ${said}: ${slip}`);
  await keep('copy');
  await page.keyboard.press('Escape');
  await closed();

  await button('Take goods back').click();
  await box(/^Come back: Sardines/, dialog).fill('1');
  await box('Why does it come back?', dialog).fill('Dented can');
  await box('Approved by', dialog).selectOption({ index: 1 });
  await sees('What the customer gets', dialog);
  await keep('return');
  const back = await inSums(dialog, 'Give back');
  await button(/^Give back/, dialog).click();
  await closed();
  await sees(/Goods back from sale/);
  await keep('returned');

  await go('#pos-shift');
  await sees('Cash that should be there');
  await keep('shift');
  const expected = await inSums(panel('Cash in the drawer'), 'Cash that should be there');
  const shiftSales = await inSums(panel('Sales of this shift'), 'Sales');
  await button(/^Count and close/).click();
  await box('Pieces of 1', main).fill(String(Math.floor(expected)));
  const cents = Math.round((expected - Math.floor(expected)) * 100);
  if (cents) await box('Pieces of 0.01').fill(String(cents));
  for (const field of ['Card slips', 'E-wallet and bank transfers', 'Cheques']) {
    const slot = main.getByLabel(field);
    if (await slot.count() === 0) continue;
    const said = await slot.locator('xpath=ancestor::div[contains(@class,"field")]').innerText();
    await slot.fill(said.match(/add up to ([\d,.]+)\./)[1]);
  }
  await keep('count');
  await button('Close the shift', main).click();
  await sees('The cash was exact');
  await keep('closed');
  await button('Print the shift report').click();
  await button('Small roll', dialog).click();
  await page.locator('[data-print="shift-report"]').waitFor();
  await keep('shift-report');
  await page.keyboard.press('Escape');
  await closed();

  await go('#reports-till-day');
  await panel('Your sales').waitFor();
  const after = await inSums(main.getByLabel('How the sales were paid', { exact: true }).last(), 'Sales');
  assert.equal(Math.round((after - before) * 100), Math.round((total - back) * 100));
  assert.equal(after, shiftSales, 'the day and its only shift sold the same');
  await sees('Exact');
  await keep('day');
  /** The page of the day and then its paper, as whoever is signed in reads them. */
  const pageAndPaper = async () => {
    const screen = await text();
    await button(/^Print/, main).click();
    const paper = await text(page.locator('[data-print="till-day"]'));
    await page.keyboard.press('Escape');
    await closed();
    return [screen, paper];
  };
  for (const read of await pageAndPaper()) {
    assert.match(read, /Net sales/);
    assert.doesNotMatch(read, /cost|profit/i, 'a cashier reads no cost and no profit');
  }

  await go('#pos-sell');
  await sees('You have no open shift');
  await keep('no-shift');

  await go('#reports-till-day');
  await panel('Your sales').waitFor();
  await shop.signAs('Owner');
  await panel('Sales and profit').waitFor({ timeout: 40000 });
  for (const read of await pageAndPaper()) assert.match(read, /Cost of goods.*Gross profit/s, 'the owner reads both');
});
