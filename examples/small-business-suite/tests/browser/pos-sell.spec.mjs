// Runs with plain node: node tests/browser/pos-sell.spec.mjs [part of a name]
// The selling screen: ten items without touching the mouse, holding, a changed price, a void, and a customer who pays later.
import assert from 'node:assert/strict';
import { barcode, check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';
const run = (name, ...rest) => (name.includes(wanted) ? check(name, ...rest) : null);
const linesOf = (main) => main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem');

await run('keyboard', 'ten items by keyboard only, faster than a queue forms', async ({ page, main, dialog, keep, sees, closed }) => {
  const keys = page.keyboard;
  const start = Date.now();
  for (const index of [1, 7, 8, 9, 14, 15, 17, 22, 28, 31]) {
    await keys.type(barcode(index));
    await keys.press('Enter');
  }
  const scanned = Date.now() - start;
  // At once, while the total is still being worked out.
  await keys.press('F9');
  await dialog.getByText('To pay', { exact: true }).waitFor();
  assert.equal(await linesOf(main).count(), 10);
  await keys.type('1000');
  await keys.press('Enter');
  await closed();
  await sees('Give change');
  const all = Date.now() - start;
  console.log(`     ten items scanned in ${scanned} ms, paid and saved after ${all} ms`);
  assert.ok(all < 15000, `it took ${all} ms`);
  await keep('done');
  await keys.type('CAN-01');
  await keys.press('Enter');
  await linesOf(main).first().waitFor();
  assert.equal(await linesOf(main).count(), 1);
});

await run('hold', 'hold, take up, change a price, void, and nothing left for the next customer', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text } = shop;
  await scan('2*CAN-02');
  await linesOf(main).first().waitFor();
  await button(/^Customer/, main).click();
  await box('Find a customer', dialog).fill('Rowena');
  await page.keyboard.press('Enter');
  await closed();
  await sees(/Rowena Pacatang/);
  await page.keyboard.press('F7');
  await box('Name to find it by', dialog).fill('Boy with the bike');
  await keep('hold');
  await page.keyboard.press('Enter');
  await closed();
  await sees('Ready for the next customer');
  await sees('Walk-in customer');
  assert.equal(await linesOf(main).count(), 0);

  await page.keyboard.press('F8');
  await dialog.getByRole('list', { name: 'Sales on hold' }).getByRole('listitem').nth(1).waitFor();
  await keep('held');
  await dialog.getByRole('listitem').filter({ hasText: 'Boy with the bike' }).getByRole('button', { name: 'Take up' }).click();
  await closed();
  await sees(/Rowena Pacatang/);
  await sees('Corned beef 150 g');

  await page.keyboard.press('F3');
  await button('Change the price', dialog).click();
  await box(/^New price for one/, dialog).fill('40');
  await box('Why?', dialog).fill('Dented');
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await keep('price');
  await button('Use this price', dialog).click();
  await closed();
  await sees('80.00');
  await page.keyboard.press('F3');
  await box('Quantity', dialog).fill('3');
  await button('Save the quantity', dialog).click();
  await closed();
  await sees('120.00');
  await page.keyboard.press('F9');
  await box('Cash received', dialog).waitFor();
  await sees('The lower price needs an approval', dialog);
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await keep('approve-more');
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await sees('No change to give');
  assert.doesNotMatch(await text(), /Rowena/);

  await button('Open this sale').click();
  await sees('What was sold');
  await sees('Dented');
  await button('Void', main).click();
  await box('Why?', dialog).fill('Wrong customer');
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await keep('void');
  await button('Void the sale', dialog).click();
  await page.locator('[data-print="void-slip"]').waitFor();
  const slip = await text(page.locator('[data-print="void-slip"]'));
  for (const said of ['VOID', 'Wrong customer', 'Approved by: Nena Bautista', '-120.00']) assert.ok(slip.includes(said), `the void slip should say ${said}: ${slip}`);
  await page.keyboard.press('Escape');
  await closed();
  await sees(/^Voided .* by Nena Bautista$/);
  await keep('voided');
});

await run('early', 'Enter pressed before the customers are read finds the customer and does not add a second one', async ({ page, main, dialog, scan, box, sees, closed }) => {
  await page.evaluate(async () => {
    const { LocalStore } = await import('./engine/local-store.mjs');
    const { list } = LocalStore.prototype;
    LocalStore.prototype.list = async function slow(type, ...rest) {
      if (type === 'customer') await new Promise((done) => { setTimeout(done, 1500); });
      return list.call(this, type, ...rest);
    };
  });
  await scan('CAN-02');
  await linesOf(main).first().waitFor();
  const typed = async (name) => {
    await page.keyboard.press('F6');
    await box('Find a customer', dialog).fill(name);
    await page.keyboard.press('Enter');
  };
  await typed('Rowena');
  await closed();
  await sees(/Rowena/);
  await typed('Zenaida Nobody');
  await dialog.getByText('Looking...').waitFor();
  assert.equal(await page.getByRole('dialog', { name: 'Add a customer' }).count(), 0);
  await dialog.getByText('Looking...').waitFor({ state: 'detached' });
  await page.keyboard.press('Enter');
  await page.getByRole('dialog', { name: 'Add a customer' }).waitFor();
  assert.equal(await box('Last name', dialog).inputValue(), 'Nobody');
});

await run('walkin', 'a customer taken off a held sale is not on the finished one', async ({ page, main, dialog, scan, button, box, sees, closed }) => {
  await scan('CAN-02');
  await linesOf(main).first().waitFor();
  await page.keyboard.press('F6');
  await box('Find a customer', dialog).fill('Rowena');
  await page.keyboard.press('Enter');
  await closed();
  await page.keyboard.press('F7');
  await box('Name to find it by', dialog).fill('Green cap');
  await page.keyboard.press('Enter');
  await closed();
  await page.keyboard.press('F8');
  await dialog.getByRole('listitem').filter({ hasText: 'Green cap' }).getByRole('button', { name: 'Take up' }).click();
  await closed();
  await page.keyboard.press('F6');
  await button('Walk-in customer', dialog).click();
  await closed();
  await page.keyboard.press('F9');
  await box('Cash received', dialog).fill('50');
  await page.keyboard.press('Enter');
  await closed();
  await sees('Give change');
  await button('Open this sale').click();
  await sees('What was sold');
  await main.getByText('Walk-in', { exact: true }).waitFor();
  assert.equal(await main.getByText(/Rowena/).count(), 0);
});

await run('account', 'a customer buys now, pays later, and gets a statement', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  await scan('RIC-01');
  await scan('SUG-01');
  await linesOf(main).nth(1).waitFor();
  await page.keyboard.press('F6');
  await box('Find a customer', dialog).fill('Marites');
  await page.keyboard.press('Enter');
  await closed();
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'On account' }).check();
  await sees(/No money is received now/, dialog);
  await keep('on-account');
  await button('Finish the sale', dialog).click();
  await closed();
  await sees(/130.00 is on the account of/);

  await go('#pos-sales');
  await sees('On account');
  await keep('sales');
  await button('Print the list').click();
  await page.locator('[data-print="sales-list"]').waitFor();
  await keep('sales-print');
  await page.keyboard.press('Escape');
  await closed();

  await go('#pos-accounts');
  await sees('Owed to the shop');
  await keep('accounts');
  await button(/^Open .*Marites|^Open Marites/, main).click();
  await sees('Sales not paid yet');
  await sees('Goods, charged to account');
  const owed = async () => Number((await main.getByText(/^Owed at the end:/).innerText()).replace(/[^\d.]/g, ''));
  await main.getByText(/^Owed at the end:/).waitFor();
  const before = await owed();
  assert.ok(before >= 130);
  await keep('account');
  await button('Collect a payment').click();
  await box('Amount to pay', dialog).fill('100');
  await box('Cash received', dialog).fill('200');
  await sees('Change 100.00', dialog);
  await keep('collect');
  await button('Save the payment', dialog).click();
  await closed();
  await sees('Received on account');
  await page.waitForFunction((was) => { const p = [...document.querySelectorAll('main p')].find((x) => x.textContent.startsWith('Owed at the end:')); return p && Number(p.textContent.replace(/[^\d.]/g, '')) !== was; }, before);
  assert.equal(Math.round((before - await owed()) * 100), 10000);
  await button('Print the statement').click();
  await page.locator('[data-print="statement"]').waitFor();
  assert.match(await text(page.locator('[data-print="statement"]')), /Amount owed/i);
  await keep('statement');
  await page.keyboard.press('Escape');
  await closed();
});

await run('reports', 'the two till reports and the list of shifts agree', async (shop) => {
  const { page, main, keep, button, go, sees, closed, text } = shop;
  await go('#reports-till-sales');
  await sees('Net sales');
  const shown = async () => (await text()).match(/Sales PHP\s*([\d,.]+)/)[1];
  const total = await shown();
  for (const [tab, name] of [['By cashier', 'cashier'], ['By payment method', 'method'], ['By item', 'item'], ['By day', 'day']]) {
    await main.getByRole('tab', { name: tab }).click();
    await sees('Save as spreadsheet');
    await keep(name);
    if (name === 'method' || name === 'item') assert.ok((await main.locator('tfoot').innerText()).includes(total), `${tab} should add up to ${total}`);
  }
  await button('Print', main).click();
  await page.locator('[data-print="till-sales"]').waitFor();
  await keep('print');
  await page.keyboard.press('Escape');
  await closed();
  await go('#reports-till-shifts');
  await sees('Open one to see its report. Tick several to add them up.');
  await main.getByRole('checkbox').first().waitFor();
  await keep('shifts');
}, { role: 'Owner' });
