// Who did it, who agreed and how much, on the screens and on real pages of paper. Run: node tests/browser/pos-who-did-it.spec.mjs [part]
// PDFS=<folder> keeps the printed pages.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const only = process.argv[2];
const run = (name, ...rest) => (!only || only === name ? check(`who-${name}`, ...rest) : null);
const agreed = { label: 'Nena Bautista' };

/** The pages a printer makes of the paper that is open. */
async function pagesOf({ page, width }, name) {
  await page.evaluate(() => { window.print = () => {}; });
  await page.getByRole('dialog').last().getByRole('button', { name: /^Print/ }).last().click();
  await page.locator('#print-root').waitFor({ state: 'attached' });
  const pdf = await page.pdf({ preferCSSPageSize: true, ...(process.env.PDFS && { path: `${process.env.PDFS}/${name}-${width}.pdf` }) });
  await page.evaluate(() => window.dispatchEvent(new Event('afterprint')));
  return pdf.toString('latin1').match(/\/Type\s*\/Page\b/g)?.length ?? 0;
}

/** Codes and amounts that stand on more than one line of the paper, and what sticks out of it. */
const faultsOf = (page, name) => page.locator(`[data-print="${name}"]`).first().evaluate((sheet) => {
  const edge = sheet.getBoundingClientRect().right;
  const code = /-?PHP [\d,.]*\d|[A-Z]+(?:-\d+)+/g;
  const faults = [];
  let codes = 0;
  const walk = document.createTreeWalker(sheet, NodeFilter.SHOW_TEXT);
  while (walk.nextNode()) {
    for (const found of walk.currentNode.data.matchAll(code)) {
      const range = document.createRange();
      range.setStart(walk.currentNode, found.index);
      range.setEnd(walk.currentNode, found.index + found[0].length);
      codes += 1;
      if (new Set([...range.getClientRects()].map((r) => Math.round(r.top))).size > 1) faults.push(`broken ${found[0]}`);
      if (range.getBoundingClientRect().right > edge + 1) faults.push(`outside ${found[0]}`);
    }
  }
  return { codes, faults };
});

const line = (main) => main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem').first();
async function forCustomer({ page, dialog, box, closed }, name) {
  await page.keyboard.press('F6');
  await box('Find a customer', dialog).fill(name);
  await page.keyboard.press('Enter');
  await closed();
}
async function onAccount({ page, dialog, button, closed }) {
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'On account' }).check();
  await button('Finish the sale', dialog).click();
  await closed();
}
const amounts = (text) => (text.match(/-?[\d,]+\.\d\d/g) ?? []).map((one) => Number(one.replaceAll(',', '')));

await run('void', 'a void names who did it and who agreed, its slip adds up, and the customer page marks it', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  await scan('RIC-01');
  await line(main).waitFor();
  await forCustomer(shop, 'Marites');
  await onAccount(shop);
  await button('Open this sale').click();
  await button(/^Collect /, main).click();
  await box('Amount to pay', dialog).fill('20');
  await box('Cash received', dialog).fill('20');
  await button('Save the payment', dialog).click();
  await closed();
  await button('Void', main).click();
  await box('Why?', dialog).fill('Wrong customer');
  await box('Approved by', dialog).selectOption(agreed);
  await button('Void the sale', dialog).click();
  const slip = page.locator('[data-print="void-slip"]');
  await slip.waitFor();
  await keep('slip');
  const said = await text(slip);
  const [total, ...paid] = amounts(said.slice(said.indexOf('TOTAL')));
  assert.equal(paid.length, 2, said);
  assert.equal(paid.reduce((all, one) => all + one, 0).toFixed(2), (-total).toFixed(2), said);
  await page.keyboard.press('Escape');
  await closed();
  await sees(/^Voided .*, approved by Nena Bautista$/);
  await sees(/Joy Salcedo\. Approved by Nena Bautista/);
  await keep('sale');

  await shop.signAs('Owner');
  await go('#reports-activity');
  const row = main.locator('tbody tr').filter({ hasText: 'Wrong customer' }).first();
  await row.waitFor();
  const listed = await text(row);
  assert.match(listed, /Joy Salcedo/);
  assert.match(listed, /Nena Bautista/);
  await keep('activity');

  await go('#setup-customers');
  await box('Search', main).or(box('Search this list', main)).first().fill('Marites');
  await main.getByRole('button', { name: /^Open .*|Marites/ }).first().click();
  await dialog.getByText(/^\d+ sales?.* in all$/).first().waitFor();
  await dialog.locator('table').filter({ hasText: 'Voided' }).first().waitFor();
  await keep('customer');
});

await run('order', 'the sales order names the supervisor who agreed to the discount', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text } = shop;
  await scan('RIC-01');
  await line(main).waitFor();
  await forCustomer(shop, 'Marites');
  await button(/^Discount/, main).click();
  await dialog.getByRole('button', { name: /Promo/ }).first().click();
  await box(/^Percent off/, dialog).fill('10');
  await box(/^Why/, dialog).fill('Regular');
  await box('Approved by', dialog).selectOption(agreed);
  await button('Give the discount', dialog).click();
  await closed();
  await button('Delivery', main).click();
  await box(/^Deliver to|^Address/, dialog).fill('Purok 3, Loay');
  await button('Deliver this sale', dialog).click();
  await closed();
  await onAccount(shop);
  await button('Open this sale').click();
  await sees(/10% off, PHP [\d.,]+ less/);
  await keep('sale');
  await button('Sales order', main).click();
  const paper = page.locator('[data-print="sales-order"]');
  await paper.getByText('Nena Bautista').waitFor();
  assert.match(await text(paper), /Joy Salcedo Prepared by Nena Bautista Approved by/);
  await keep('order');
});

await run('paper', 'the prints of Activity and of a statement keep every code on one line and take few pages', async (shop) => {
  const { page, main, dialog, keep, button, box, go, sees } = shop;
  await go('#reports-activity');
  await button('This month', main).click();
  await main.locator('tbody tr').first().waitFor();
  await button('Print', main).click();
  await page.locator('[data-print="activity-log"]').waitFor();
  const rows = await page.locator('[data-print="activity-log"] .sheet-table tbody tr').count();
  await keep('activity');
  const list = await faultsOf(page, 'activity-log');
  assert.ok(list.codes > 10, `${list.codes} codes`);
  assert.deepEqual(list.faults, []);
  const pages = await pagesOf(shop, 'activity');
  console.log(`     ${rows} rows of activity on ${pages} pages`);
  assert.ok(rows > 10 && pages <= Math.ceil(rows / 15), `${rows} rows took ${pages} pages`);
  await page.keyboard.press('Escape');

  await go('#setup-customers');
  await box('Search', main).or(box('Search this list', main)).first().fill('Marites');
  await main.getByRole('button', { name: /^Open .*|Marites/ }).first().click();
  await button('Statement of account', dialog).click();
  await button('Print the statement', dialog).click();
  await page.locator('[data-print="statement"]').waitFor();
  await keep('statement');
  const statement = await faultsOf(page, 'statement');
  assert.ok(statement.codes > 0);
  assert.deepEqual(statement.faults, []);
  await pagesOf(shop, 'statement');
}, { role: 'Owner', start: 'reports-activity' });

await run('people', 'a second cashier on the staff list does not take the name of the practice cashier', async (shop) => {
  const { main, dialog, keep, button, box, sees, closed, page } = shop;
  await button(/^Add/, main).click();
  await box('Name', dialog).fill('Aaron Abad');
  await box('Position', dialog).fill('Cashier');
  await button(/^Save|^Add/, dialog).click();
  await closed();
  await sees('Aaron Abad');
  await shop.signAs('Cashier');
  await page.getByText('Joy Salcedo').first().waitFor({ state: 'attached' });
  assert.equal(await page.locator('nav, header, aside').getByText('Aaron Abad').count(), 0);
  await keep('cashier');
}, { role: 'Owner', start: 'setup-staff' });
