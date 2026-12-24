// Runs with plain node: node tests/browser/pos-no-vat.spec.mjs [part of a name]
// A shop that is not registered for VAT: no screen, report or paper of the till speaks of it. The same walk on a registered shop does find it.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';

/** Every place where the till shows money, with what it says there. */
async function walk(shop) {
  const said = {};
  await sellAndPrint(shop, said);
  await lookAtReports(shop, said);
  return said;
}

function notesFor({ page, main, keep, closed, text }, said) {
  const note = async (name, scope = main) => { said[name] = await text(scope); await keep(name); };
  const paper = async (name, id = name) => { const sheet = page.locator(`[data-print="${id}"]`); await sheet.waitFor(); await note(`paper-${name}`, sheet); await page.keyboard.press('Escape'); await closed(); };
  return { note, paper };
}

async function sellAndPrint(shop, said) {
  const { page, main, dialog, scan, button, box, sees, closed } = shop;
  const { note, paper } = notesFor(shop, said);
  const items = main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem');
  await button(/^Store, /, main).click();

  await scan('2*MED-03');
  await scan('RIC-01');
  await items.nth(1).waitFor();
  await button('Delivery', main).click();
  await button('Choose the customer', dialog).click();
  await box('Find a customer', dialog).fill('Rowena');
  await page.keyboard.press('Enter');
  await closed();
  await button('Delivery', main).click();
  await box('Deliver to', dialog).fill('Purok 3');
  await button('Deliver this sale', dialog).click();
  await closed();
  await page.keyboard.press('F4');
  await button(/Senior citizen/, dialog).click();
  await box('Senior ID number', dialog).fill('OSCA-1');
  await box('Name on the ID', dialog).fill('Rowena Pacatang');
  await sees(/How it is worked out/, dialog);
  await note('discount', dialog);
  await page.keyboard.press('Enter');
  await closed();
  await sees('Discount by law');
  await note('sell');
  await page.keyboard.press('F9');
  await box('Cash received', dialog).waitFor();
  await note('pay', dialog);
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await button('Sales order', main).click();
  await paper('sales-order');
  await button('Open this sale').click();
  await sees('What was sold');
  await note('sale');
  await button('Print a copy').click();
  await paper('sale-slip');
  await button('Delivery slip', main).click();
  await box('Show the amounts', dialog).check();
  await button('Show the slip', dialog).click();
  await paper('delivery-slip');
}

async function lookAtReports(shop, said) {
  const { page, main, dialog, button, sees, go } = shop;
  const { note, paper } = notesFor(shop, said);
  await go('#pos-sales');
  await main.getByLabel('Totals').first().waitFor();
  await note('sales');
  await button('Print the list').click();
  await paper('sales-list');
  await go('#pos-shift');
  await sees('Sales of this shift');
  await note('shift');
  await button('Print the shift report').click();
  await button('Full page', dialog).click();
  await paper('shift-report');
  await go('#reports-till-day');
  await sees('How the sales were paid');
  await note('till-day');
  await page.getByRole('button', { name: 'Print', exact: true }).click();
  await paper('till-day');
  await go('#reports-till-sales');
  for (const tab of ['By cashier', 'By payment method', 'By item', 'By day']) {
    await page.getByRole('tab', { name: tab }).click();
    await note(`till-sales-${tab.slice(3).replace(/ /g, '-')}`);
    await page.getByRole('button', { name: 'Print', exact: true }).click();
    await paper(`till-sales-${tab.slice(3).replace(/ /g, '-')}`, 'till-sales');
  }
}

const PLACES = 21;
const namesVat = (said) => Object.entries(said).filter(([, text]) => /VAT/i.test(text)).map(([name]) => name);

if ('none'.includes(wanted)) {
  await check('no-vat', 'a shop that is not registered sees no VAT anywhere at the till', async (shop) => {
    const said = await walk(shop);
    assert.equal(Object.keys(said).length, PLACES);
    assert.deepEqual(namesVat(said), []);
  }, { role: 'Supervisor', vat: false });
}
if ('registered'.includes(wanted)) {
  await check('with-vat', 'a registered shop sees its VAT', async (shop) => {
    const said = await walk(shop);
    assert.equal(Object.keys(said).length, PLACES);
    // All but the payment dialog, and the money by payment method with its paper.
    assert.equal(namesVat(said).length, PLACES - 3);
  }, { role: 'Supervisor' });
}
